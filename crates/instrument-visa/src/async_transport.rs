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
    // visa-rs 0.7.1 uses io::Error::other for both submission and
    // completion failures on the Tokio path.
    let status = err
        .get_ref()
        .and_then(|e| e.downcast_ref::<visa_rs::Error>());
    if err.kind() == io::ErrorKind::TimedOut
        || status.copied().is_some_and(crate::error::is_timeout)
    {
        Error::Timeout
    } else {
        Error::Transport(TransportError::Io(err.to_string()))
    }
}

/// Async VISA instrument session transport.
pub struct VisaAsyncTransport {
    adapter: Option<InstrumentTokioAdapter>,
    identity: TransportIdentity,
}

impl VisaAsyncTransport {
    /// Preserve an existing caller-configured adapter, including buffered
    /// bytes and pending jobs. Use try_new for a newly opened VISA session.
    pub fn new(adapter: InstrumentTokioAdapter, identity: TransportIdentity) -> Self {
        Self {
            adapter: Some(adapter),
            identity,
        }
    }

    /// Configure a newly opened async instrument before creating the adapter.
    /// Close the session on framing failure.
    pub fn try_new(io: visa_rs::AsyncInstrument, identity: TransportIdentity) -> Result<Self> {
        // AsyncInstrument::new enables termination. Apply GPIB framing after
        // that transition, before the adapter can hold pending transfers.
        if let Err(error) = crate::framing::configure(io.instrument()) {
            return Err(crate::framing::close_failed_setup(io.into(), error));
        }
        Ok(Self::new(io.into(), identity))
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
            let adapter = self
                .adapter
                .as_mut()
                .ok_or_else(|| Error::Transport(TransportError::Closed))?;
            adapter.write_all(data).await.map_err(map_io_error)?;
            // In visa-rs 0.7.1 poll_write reports acceptance before completion.
            // An empty write checks that last job without starting another one
            // or invoking viFlush on a provider that may not support it.
            adapter.write(&[]).await.map_err(map_io_error)?;
            Ok(())
        })
    }

    fn read<'a>(
        &'a mut self,
        buf: &'a mut [u8],
    ) -> Pin<Box<dyn Future<Output = Result<usize>> + Send + 'a>> {
        Box::pin(async move {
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
