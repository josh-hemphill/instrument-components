use crate::error::map_visa_error;
use crate::transport::visa_timeout_ms;
use instrument_core::async_transport::AsyncTransport;
use instrument_core::connect::ConnectOptions;
use instrument_core::error::{Error, Result, TransportError};
use instrument_core::transport::TransportIdentity;
use std::future::Future;
use std::io;
use std::pin::Pin;
use std::time::Duration;
use tokio::io::{AsyncReadExt, AsyncWriteExt};
use visa_rs::enums::attribute::{AttrTmoValue, HasAttribute};
use visa_rs::prelude::Instrument;
use visa_rs::InstrumentTokioAdapter;

fn map_io_error(err: io::Error) -> Error {
    if err.kind() == io::ErrorKind::TimedOut {
        Error::Timeout
    } else {
        Error::Transport(TransportError::Io(err.to_string()))
    }
}

/// Async VISA instrument session transport.
pub struct VisaAsyncTransport {
    adapter: Option<InstrumentTokioAdapter>,
    framing: visa_rs::Result<()>,
    identity: TransportIdentity,
}

impl VisaAsyncTransport {
    /// Wrap an idle, drained adapter. Converting an adapter with outstanding
    /// jobs cancels them. Prefer try_new for immediate setup error reporting.
    pub fn new(adapter: InstrumentTokioAdapter, identity: TransportIdentity) -> Self {
        // AsyncInstrument::new enables termination, so apply the GPIB policy
        // after that transition. Keep the installed handler for future calls.
        let io: visa_rs::AsyncInstrument = adapter.into();
        Self {
            framing: crate::framing::configure(io.instrument()),
            adapter: Some(io.into()),
            identity,
        }
    }

    /// Configure an idle, drained adapter and close its session on failure.
    pub fn try_new(adapter: InstrumentTokioAdapter, identity: TransportIdentity) -> Result<Self> {
        let transport = Self::new(adapter, identity);
        if let Err(error) = transport.framing {
            let adapter = transport.adapter.expect("new transport owns an adapter");
            return Err(crate::framing::close_failed_setup(adapter.into(), error));
        }
        Ok(transport)
    }

    pub fn adapter(&self) -> Option<&InstrumentTokioAdapter> {
        self.adapter.as_ref()
    }

    pub fn adapter_mut(&mut self) -> Option<&mut InstrumentTokioAdapter> {
        self.adapter.as_mut()
    }

    fn with_sync_instrument<F>(&mut self, f: F) -> Result<()>
    where
        F: FnOnce(&Instrument) -> Result<()>,
    {
        self.framing.map_err(map_visa_error)?;
        let adapter = self
            .adapter
            .take()
            .ok_or_else(|| Error::Transport(TransportError::Closed))?;
        // Recreating AsyncInstrument here would enable LF termination again.
        let io: visa_rs::AsyncInstrument = adapter.into();
        let result = f(io.instrument());
        self.adapter = Some(io.into());
        result
    }
}

impl AsyncTransport for VisaAsyncTransport {
    fn write<'a>(
        &'a mut self,
        data: &'a [u8],
    ) -> Pin<Box<dyn Future<Output = Result<()>> + Send + 'a>> {
        Box::pin(async move {
            self.framing.map_err(map_visa_error)?;
            let adapter = self
                .adapter
                .as_mut()
                .ok_or_else(|| Error::Transport(TransportError::Closed))?;
            adapter.write_all(data).await.map_err(map_io_error)
        })
    }

    fn read<'a>(
        &'a mut self,
        buf: &'a mut [u8],
    ) -> Pin<Box<dyn Future<Output = Result<usize>> + Send + 'a>> {
        Box::pin(async move {
            self.framing.map_err(map_visa_error)?;
            let adapter = self
                .adapter
                .as_mut()
                .ok_or_else(|| Error::Transport(TransportError::Closed))?;
            match adapter.read(buf).await {
                Ok(0) => Err(Error::Transport(TransportError::Closed)),
                Ok(n) => Ok(n),
                Err(e) => Err(map_io_error(e)),
            }
        })
    }

    fn clear<'a>(&'a mut self) -> Pin<Box<dyn Future<Output = Result<()>> + Send + 'a>> {
        Box::pin(async move {
            self.with_sync_instrument(|instr| instr.clear().map_err(crate::error::map_clear_error))
        })
    }

    fn set_read_timeout<'a>(
        &'a mut self,
        timeout: Duration,
    ) -> Pin<Box<dyn Future<Output = Result<()>> + Send + 'a>> {
        Box::pin(async move { self.apply_read_timeout(timeout) })
    }

    fn apply_read_timeout(&mut self, timeout: Duration) -> Result<()> {
        let attr = AttrTmoValue::new_checked(visa_timeout_ms(timeout))
            .ok_or_else(|| Error::Parse("invalid VISA timeout value".into()))?;
        self.with_sync_instrument(move |instr| instr.set_attr(attr).map_err(map_visa_error))
    }

    fn identity(&self) -> TransportIdentity {
        self.identity.clone()
    }

    fn configure<'a>(
        &'a mut self,
        opts: &'a ConnectOptions,
    ) -> Pin<Box<dyn Future<Output = Result<()>> + Send + 'a>> {
        let timeout = opts.io_timeout();
        Box::pin(async move { self.set_read_timeout(timeout).await })
    }
}
