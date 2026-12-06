//! Optional driver-SDK GPIB message connector. No vendor profiles or model policy.
use crate::SharedRm;
use instrument_api::*;
use instrument_scpi::{coordination::*, eoi::*, *};
use std::{collections::BTreeMap, ffi::CString, sync::Arc, time::Duration};
use visa_rs::{
    prelude::{AccessMode, AsResourceManager, Instrument},
    session::{AsRawSs, IntoRawSs},
};
fn err(kind: ErrorKind, text: impl Into<String>) -> DriverError {
    DriverError::new(kind, text)
}
fn native(status: visa_rs::vs::ViStatus) -> Result<()> {
    if status < 0 {
        Err(err(
            if status == visa_rs::vs::VI_ERROR_TMO as visa_rs::vs::ViStatus {
                ErrorKind::Timeout
            } else {
                ErrorKind::Transport
            },
            format!("VISA status {status}"),
        ))
    } else {
        Ok(())
    }
}
fn attr_u16(i: &Instrument, attribute: visa_rs::vs::ViAttr) -> Result<u16> {
    let mut value = 0u16; // VISA declares these selected attributes ViUInt16.
    native(unsafe {
        visa_rs::vs::viGetAttribute(i.as_raw_ss(), attribute, (&mut value as *mut u16).cast())
    })?;
    Ok(value)
}
fn resource_class(i: &Instrument) -> Result<String> {
    // VISA ViRsrc resource-class strings are bounded by VI_FIND_BUFLEN (256).
    let mut bytes = [0u8; 256];
    native(unsafe {
        visa_rs::vs::viGetAttribute(
            i.as_raw_ss(),
            visa_rs::vs::VI_ATTR_RSRC_CLASS as _,
            bytes.as_mut_ptr().cast(),
        )
    })?;
    let end = bytes
        .iter()
        .position(|v| *v == 0)
        .ok_or_else(|| err(ErrorKind::Parse, "Unterminated VISA resource class"))?;
    if !bytes[..end].iter().all(u8::is_ascii_alphabetic) {
        return Err(err(ErrorKind::Parse, "Malformed VISA resource class"));
    }
    String::from_utf8(bytes[..end].to_vec())
        .map_err(|_| err(ErrorKind::Parse, "Malformed VISA resource class"))
}
fn set(
    i: &Instrument,
    attribute: visa_rs::vs::ViAttr,
    value: visa_rs::vs::ViAttrState,
) -> Result<()> {
    native(unsafe { visa_rs::vs::viSetAttribute(i.as_raw_ss(), attribute, value) })
}
fn timeout(i: &Instrument, value: Duration) -> Result<()> {
    if value.is_zero() {
        return Err(err(ErrorKind::Timeout, "VISA deadline expired"));
    }
    let ms = value
        .as_millis()
        .saturating_add(u128::from(!value.subsec_nanos().is_multiple_of(1_000_000)))
        .clamp(1, 3600000);
    set(i, visa_rs::vs::VI_ATTR_TMO_VALUE as _, ms as _)
}
fn open(rm: &SharedRm, name: &str, time: Duration) -> Result<Instrument> {
    let resource = CString::new(name)
        .map_err(|_| err(ErrorKind::InvalidArgument, "NUL in resource name"))?
        .into();
    rm.strong()
        .open(&resource, AccessMode::NO_LOCK, time)
        .map_err(|e| {
            let code: visa_rs::vs::ViStatus = e.into();
            native(code).unwrap_err()
        })
}
fn key(e: &Endpoint) -> (String, String) {
    (e.scheme.trim().to_ascii_lowercase(), e.address.clone())
}
struct Source {
    rm: SharedRm,
    routes: BTreeMap<(String, String), BusBinding>,
    timeout: Duration,
    max: usize,
    terminator: Vec<u8>,
    text_termination: TextTermination,
}
impl Connector for Source {
    fn open(&self, c: &OpenContext<'_>) -> Result<Box<dyn MessageIo>> {
        if c.ownership != ConnectionOwnership::Owned {
            return Err(err(
                ErrorKind::InvalidArgument,
                "Allocating VISA provider requires Owned",
            ));
        }
        let b = self
            .routes
            .get(&key(&c.candidate.endpoint))
            .ok_or_else(|| err(ErrorKind::InvalidArgument, "Unresolved GPIB endpoint"))?;
        let i = open(&self.rm, &c.candidate.endpoint.address, self.timeout)?;
        if resource_class(&i)? != "INSTR"
            || attr_u16(&i, visa_rs::vs::VI_ATTR_INTF_TYPE as _)? != 1
            || u32::from(attr_u16(&i, visa_rs::vs::VI_ATTR_INTF_NUM as _)?) != b.bus.board
            || attr_u16(&i, visa_rs::vs::VI_ATTR_GPIB_PRIMARY_ADDR as _)?
                != u16::from(b.device.primary)
            || attr_u16(&i, visa_rs::vs::VI_ATTR_GPIB_SECONDARY_ADDR as _)?
                != b.device.secondary.map(u16::from).unwrap_or(65535)
        {
            return Err(err(
                ErrorKind::DriverContractViolation,
                "Resolved VISA identity differs from binding",
            ));
        }
        set(&i, visa_rs::vs::VI_ATTR_TERMCHAR_EN as _, 0)?;
        set(&i, visa_rs::vs::VI_ATTR_SUPPRESS_END_EN as _, 0)?;
        set(&i, visa_rs::vs::VI_ATTR_SEND_END_EN as _, 1)?;
        Ok(Box::new(
            EoiMessageIo::new(
                Port {
                    instrument: Some(i),
                    _rm: self.rm.clone(),
                },
                self.timeout,
                self.max,
                &self.terminator,
            )?
            .with_text_termination(self.text_termination),
        ))
    }
}
/// Bind all aliases to the same resolved address and share one coordinator across
/// this provider's connectors. Bus registration and IFC policy are explicit.
pub struct GpibMessageConnector {
    inner: CoordinatedConnector,
}
impl GpibMessageConnector {
    pub fn new(
        rm: SharedRm,
        coordinator: BusCoordinator,
        bindings: Vec<BusBinding>,
        timeout: Duration,
        max: usize,
        terminator: &[u8],
    ) -> Result<Self> {
        Self::with_text_policy(
            rm,
            coordinator,
            bindings,
            timeout,
            max,
            terminator,
            TextTermination::LineFeed,
        )
    }
    /// END-only text is an explicit host policy for instruments with no LF.
    pub fn with_text_policy(
        rm: SharedRm,
        coordinator: BusCoordinator,
        bindings: Vec<BusBinding>,
        timeout: Duration,
        max: usize,
        terminator: &[u8],
        text_termination: TextTermination,
    ) -> Result<Self> {
        if timeout.is_zero()
            || timeout > Duration::from_secs(3600)
            || max == 0
            || max > 1_000_000
            || ![b"".as_slice(), b"\n".as_slice(), b"\r\n".as_slice()].contains(&terminator)
        {
            return Err(err(
                ErrorKind::InvalidArgument,
                "Invalid GPIB message policy",
            ));
        }
        let source = Source {
            rm,
            routes: bindings
                .iter()
                .map(|b| (key(&b.endpoint), b.clone()))
                .collect(),
            timeout,
            max,
            terminator: terminator.into(),
            text_termination,
        };
        Ok(Self {
            inner: CoordinatedConnector::new(Arc::new(source), coordinator, bindings)?,
        })
    }
}
impl Connector for GpibMessageConnector {
    fn open(&self, c: &OpenContext<'_>) -> Result<Box<dyn MessageIo>> {
        self.inner.open(c)
    }
}
struct Port {
    instrument: Option<Instrument>,
    _rm: SharedRm,
}
impl Port {
    fn i(&self) -> Result<&Instrument> {
        self.instrument
            .as_ref()
            .ok_or_else(|| err(ErrorKind::SessionClosed, "VISA resource closed"))
    }
}
impl EoiPort for Port {
    fn write_complete(&mut self, bytes: &[u8], remaining: Duration) -> Result<()> {
        let i = self.i()?;
        timeout(i, remaining)?;
        let mut count = 0;
        let status = unsafe {
            visa_rs::vs::viWrite(i.as_raw_ss(), bytes.as_ptr(), bytes.len() as _, &mut count)
        };
        native(status)?;
        if count as usize != bytes.len() {
            return Err(err(ErrorKind::Transport, "Partial VISA write"));
        }
        Ok(())
    }
    fn read(&mut self, bytes: &mut [u8], remaining: Duration) -> Result<(usize, bool)> {
        let i = self.i()?;
        timeout(i, remaining)?;
        let mut count = 0;
        let status = unsafe {
            visa_rs::vs::viRead(
                i.as_raw_ss(),
                bytes.as_mut_ptr(),
                bytes.len() as _,
                &mut count,
            )
        };
        native(status)?;
        if status != visa_rs::vs::VI_SUCCESS as visa_rs::vs::ViStatus
            && status != visa_rs::vs::VI_SUCCESS_MAX_CNT as visa_rs::vs::ViStatus
        {
            return Err(err(
                ErrorKind::Parse,
                "VISA read lacks END/count completion",
            ));
        }
        if count as usize > bytes.len()
            || status == visa_rs::vs::VI_SUCCESS_MAX_CNT as visa_rs::vs::ViStatus
                && count as usize != bytes.len()
        {
            return Err(err(
                ErrorKind::Parse,
                "VISA count completion contradicts buffer size",
            ));
        }
        Ok((
            count as usize,
            status == visa_rs::vs::VI_SUCCESS as visa_rs::vs::ViStatus,
        ))
    }
    fn read_status_byte(&mut self, remaining: Duration) -> Result<u8> {
        let i = self.i()?;
        timeout(i, remaining)?;
        let mut stb = 0;
        native(unsafe { visa_rs::vs::viReadSTB(i.as_raw_ss(), &mut stb) })?;
        u8::try_from(stb).map_err(|_| err(ErrorKind::Parse, "VISA status byte exceeds8bits"))
    }
    fn device_clear(&mut self, remaining: Duration) -> Result<()> {
        let i = self.i()?;
        timeout(i, remaining)?;
        native(unsafe { visa_rs::vs::viClear(i.as_raw_ss()) })
    }
    fn close(&mut self) -> Result<()> {
        if let Some(instrument) = self.instrument.take() {
            // Consume ownership once; neither error nor Drop retries viClose.
            native(unsafe { visa_rs::vs::viClose(instrument.into_raw_ss()) })
        } else {
            Ok(())
        }
    }
}
/// Passive identity-bound interface resource; only explicit IFC is issued.
/// VISA does not promise that its I/O timeout preempts IFC. The coordinator keeps
/// admission fenced until native return and checks the elapsed budget afterwards.
pub struct VisaInterfaceClear {
    bus: BusKey,
    instrument: Instrument,
    _rm: SharedRm,
}
impl VisaInterfaceClear {
    pub fn open(
        rm: &SharedRm,
        resource: &str,
        expected_bus: BusKey,
        time: Duration,
    ) -> Result<Self> {
        let i = open(rm, resource, time)?;
        if resource_class(&i)? != "INTFC"
            || attr_u16(&i, visa_rs::vs::VI_ATTR_GPIB_SYS_CNTRL_STATE as _)? == 0
            || attr_u16(&i, visa_rs::vs::VI_ATTR_INTF_TYPE as _)? != 1
            || u32::from(attr_u16(&i, visa_rs::vs::VI_ATTR_INTF_NUM as _)?) != expected_bus.board
        {
            return Err(err(
                ErrorKind::InvalidArgument,
                "VISA interface board mismatch",
            ));
        }
        Ok(Self {
            bus: expected_bus,
            instrument: i,
            _rm: rm.clone(),
        })
    }
}
impl InterfaceClear for VisaInterfaceClear {
    fn bound_bus(&self) -> Option<&BusKey> {
        Some(&self.bus)
    }
    fn clear_interface(&self, remaining: Duration) -> Result<()> {
        timeout(&self.instrument, remaining)?;
        native(unsafe { visa_rs::vs::viGpibSendIFC(self.instrument.as_raw_ss()) })
    }
}
