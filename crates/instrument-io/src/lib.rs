//! Checked LF/CRLF single-reply exchanges. No SCPI, device discovery, retries,
//! unsolicited-message correlation, flush recovery, or implicit worker bridge.
//! Failed attempted exchanges retain a quarantine until the session is closed.
use instrument_api::cancellation::CancellationFlag;
use std::{
    fmt,
    sync::{Arc, Mutex},
    time::{Duration, Instant},
};
#[cfg(feature = "async")]
use std::{future::Future, pin::Pin};

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum LineErrorCode {
    InvalidInput,
    Busy,
    CancelledBeforeDispatch,
    Cancelled,
    Timeout,
    SessionQuarantined,
    SessionClosed,
    Framing,
    ProviderContractViolation,
    Transport,
    UnsupportedPort,
}
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct LineError {
    pub code: LineErrorCode,
    pub message: String,
    pub dispatch_attempted: bool,
    pub provider_error: Option<PortError>,
}
impl fmt::Display for LineError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        write!(f, "{:?}: {}", self.code, self.message)
    }
}
impl std::error::Error for LineError {
    fn source(&self) -> Option<&(dyn std::error::Error + 'static)> {
        self.provider_error
            .as_ref()
            .map(|e| e as &dyn std::error::Error)
    }
}
pub type Result<T> = std::result::Result<T, LineError>;
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum PortErrorKind {
    Cancelled,
    Timeout,
    Transport,
}
/// Provider errors cannot claim an exchange was untouched or mutate its lifecycle.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct PortError {
    pub kind: PortErrorKind,
    pub message: String,
}
impl fmt::Display for PortError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        write!(f, "{}", self.message)
    }
}
impl std::error::Error for PortError {}
pub type PortResult<T> = std::result::Result<T, PortError>;
#[derive(Clone, Copy, Debug)]
pub struct LineOptions {
    pub maximum_request_bytes: usize,
    pub maximum_reply_bytes: usize,
    pub one_reply_per_request: bool,
}
/// Transfers honor remaining bound, return positive progress, and retain no
/// buffer/host access after return. Count is passive, reliable local state;
/// None is refused. Even zero cannot prove future peer silence.
pub trait BoundedBytePort {
    fn buffered_byte_count(&self) -> PortResult<Option<usize>>;
    fn write(&mut self, bytes: &[u8], remaining: Duration) -> PortResult<usize>;
    fn read(&mut self, bytes: &mut [u8], remaining: Duration) -> PortResult<usize>;
    /// Resource-only close must be synchronous/nonblocking. Use an externally
    /// owned worker for SDK close that cannot meet this contract.
    fn close(&mut self) -> PortResult<()>;
}
#[cfg(feature = "async")]
pub type PortFuture<'a, T> = Pin<Box<dyn Future<Output = PortResult<T>> + Send + 'a>>;
/// Genuine async: completion, fault AND future drop stop ALL host/buffer access.
/// Every call honors remaining bound even without cancellation. No implicit
/// blocking bridge. Cancellation uses atomic flags, never user callbacks.
#[cfg(feature = "async")]
pub trait AsyncBoundedBytePort: Send {
    fn buffered_byte_count(&self) -> PortResult<Option<usize>>;
    fn write<'a>(
        &'a mut self,
        bytes: &'a [u8],
        remaining: Duration,
        stop: PortStop,
    ) -> PortFuture<'a, usize>;
    fn read<'a>(
        &'a mut self,
        bytes: &'a mut [u8],
        remaining: Duration,
        stop: PortStop,
    ) -> PortFuture<'a, usize>;
    fn close(&mut self) -> PortResult<()>;
}
/// Injectable monotonic clock. Regressing clocks are refused.
pub trait MonotonicClock: Send + Sync {
    fn now(&self) -> Duration;
}
struct SystemClock(Instant);
impl MonotonicClock for SystemClock {
    fn now(&self) -> Duration {
        self.0.elapsed()
    }
}
#[derive(Clone, Debug, Default)]
pub struct LineStatus {
    pub closing: bool,
    pub closed: bool,
    pub quarantined: bool,
    pub active: bool,
    pub close_result: Option<PortResult<()>>,
}
#[derive(Clone, Default)]
pub struct LineControl(Arc<Mutex<LineStatus>>);
impl LineControl {
    /// Only fences; no provider callback or join occurs on this ingress.
    pub fn request_close(&self) {
        self.0.lock().unwrap_or_else(|p| p.into_inner()).closing = true;
    }
    pub fn status(&self) -> LineStatus {
        self.0.lock().unwrap_or_else(|p| p.into_inner()).clone()
    }
}
#[derive(Clone)]
pub struct PortStop {
    caller: CancellationFlag,
    control: LineControl,
}
impl PortStop {
    pub fn is_cancelled(&self) -> bool {
        self.caller.is_cancelled() || self.control.status().closing
    }
}
struct Exchange {
    stop: PortStop,
    attempted: bool,
    completed: bool,
}
impl Exchange {
    fn enter(control: &LineControl, caller: &CancellationFlag) -> Result<Self> {
        let mut state = control.0.lock().unwrap_or_else(|p| p.into_inner());
        if caller.is_cancelled() {
            return Err(fail(
                LineErrorCode::CancelledBeforeDispatch,
                "Canceled before admission",
            ));
        }
        if state.closing {
            return Err(fail(LineErrorCode::SessionClosed, "Session closing"));
        }
        if state.quarantined {
            return Err(fail(
                LineErrorCode::SessionQuarantined,
                "Peer-boundary recovery required",
            ));
        }
        if state.active {
            return Err(fail(LineErrorCode::Busy, "Another exchange owns session"));
        }
        state.active = true;
        Ok(Self {
            stop: PortStop {
                caller: caller.clone(),
                control: control.clone(),
            },
            attempted: false,
            completed: false,
        })
    }
    fn check(&self) -> Result<()> {
        if self.stop.is_cancelled() {
            return Err(self.cancelled());
        }
        Ok(())
    }
    fn cancelled(&self) -> LineError {
        self.label(fail(
            if self.attempted {
                LineErrorCode::Cancelled
            } else {
                LineErrorCode::CancelledBeforeDispatch
            },
            "Exchange stopped",
        ))
    }
    fn permit(&mut self, wire: bool) -> Result<()> {
        let state = self
            .stop
            .control
            .0
            .lock()
            .unwrap_or_else(|p| p.into_inner());
        if self.stop.caller.is_cancelled() || state.closing {
            return Err(self.cancelled());
        }
        if wire {
            self.attempted = true;
        } // dispatch-vs-close linearization point
        Ok(())
    }
    fn label(&self, mut failure: LineError) -> LineError {
        failure.dispatch_attempted = self.attempted;
        failure
    }
    fn provider<T>(&self, result: PortResult<T>) -> Result<T> {
        result.map_err(|provider| LineError {
            code: match provider.kind {
                PortErrorKind::Timeout => LineErrorCode::Timeout,
                PortErrorKind::Cancelled if self.stop.is_cancelled() => {
                    if self.attempted {
                        LineErrorCode::Cancelled
                    } else {
                        LineErrorCode::CancelledBeforeDispatch
                    }
                }
                _ => LineErrorCode::Transport,
            },
            message: "Byte provider failed".into(),
            dispatch_attempted: self.attempted,
            provider_error: Some(provider),
        })
    }
    fn finish<T>(&mut self, result: Result<T>) -> Result<T> {
        let mut state = self
            .stop
            .control
            .0
            .lock()
            .unwrap_or_else(|p| p.into_inner());
        // Result acceptance shares the same mutex as RequestClose.
        let result = if result.is_ok() && (self.stop.caller.is_cancelled() || state.closing) {
            Err(self.cancelled())
        } else {
            result
        };
        if let Err(error) = &result {
            if self.attempted
                || matches!(
                    error.code,
                    LineErrorCode::Framing
                        | LineErrorCode::Transport
                        | LineErrorCode::ProviderContractViolation
                )
            {
                state.quarantined = true;
            }
        }
        state.active = false;
        self.completed = true;
        result.map_err(|error| self.label(error))
    }
}
impl Drop for Exchange {
    fn drop(&mut self) {
        if !self.completed {
            let mut state = self
                .stop
                .control
                .0
                .lock()
                .unwrap_or_else(|p| p.into_inner());
            state.quarantined |= self.attempted || std::thread::panicking();
            state.active = false;
        }
    }
}
fn fail(code: LineErrorCode, message: &str) -> LineError {
    LineError {
        code,
        message: message.into(),
        dispatch_attempted: false,
        provider_error: None,
    }
}
fn options_valid(options: LineOptions) -> Result<()> {
    if !(1..=1_000_000).contains(&options.maximum_request_bytes)
        || !(1..=1_000_000).contains(&options.maximum_reply_bytes)
        || !options.one_reply_per_request
    {
        return Err(fail(
            LineErrorCode::InvalidInput,
            "Explicit bounded single-reply options required",
        ));
    }
    Ok(())
}
fn request_valid(command: &str, options: LineOptions, timeout: Duration) -> Result<()> {
    if command.is_empty()
        || command.len() > options.maximum_request_bytes
        || !command.bytes().all(|b| (32..=126).contains(&b))
        || timeout.is_zero()
        || timeout > Duration::from_secs(600)
    {
        return Err(fail(
            LineErrorCode::InvalidInput,
            "Bounded printable command and positive deadline <=600s required",
        ));
    }
    Ok(())
}
struct Deadline<'a> {
    clock: &'a dyn MonotonicClock,
    start: Duration,
    timeout: Duration,
    last: Mutex<Duration>,
}
impl Deadline<'_> {
    fn remaining(&self, exchange: &Exchange) -> Result<Duration> {
        exchange.check()?;
        let now = self.clock.now();
        let mut last = self.last.lock().unwrap_or_else(|p| p.into_inner());
        let previous = std::mem::replace(&mut *last, now);
        drop(last);
        if now < previous {
            return Err(fail(
                LineErrorCode::ProviderContractViolation,
                "Monotonic clock regressed",
            ));
        }
        let elapsed = now.checked_sub(self.start).ok_or_else(|| {
            fail(
                LineErrorCode::ProviderContractViolation,
                "Monotonic clock regressed",
            )
        })?;
        let remaining = self
            .timeout
            .checked_sub(elapsed)
            .filter(|remaining| !remaining.is_zero())
            .ok_or_else(|| fail(LineErrorCode::Timeout, "Exchange deadline expired"))?;
        exchange.check()?;
        Ok(remaining)
    }
}
fn buffered(count: Option<usize>) -> Result<()> {
    match count {
        Some(0) => Ok(()),
        None => Err(fail(
            LineErrorCode::UnsupportedPort,
            "Reliable buffered byte count required",
        )),
        _ => Err(fail(LineErrorCode::Framing, "Unexpected buffered bytes")),
    }
}
fn progress(count: usize, maximum: usize) -> Result<()> {
    if count == 0 || count > maximum {
        Err(fail(
            LineErrorCode::ProviderContractViolation,
            "Invalid byte progress",
        ))
    } else {
        Ok(())
    }
}
struct Frame {
    body: Vec<u8>,
    maximum: usize,
    carriage_return: bool,
}
impl Frame {
    fn new(maximum: usize) -> Self {
        Self {
            body: Vec::new(),
            maximum,
            carriage_return: false,
        }
    }
    fn accept(&mut self, next: u8) -> Result<bool> {
        if next == 10 {
            return Ok(true);
        }
        if self.carriage_return {
            return Err(fail(LineErrorCode::Framing, "CR must precede LF"));
        }
        if next == 13 {
            self.carriage_return = true;
            return Ok(false);
        }
        if !(32..=126).contains(&next) || self.body.len() == self.maximum {
            return Err(fail(LineErrorCode::Framing, "Malformed or oversized reply"));
        }
        self.body.push(next);
        Ok(false)
    }
    fn body(self) -> String {
        String::from_utf8(self.body).expect("frame checked printable ASCII")
    }
}
/// Exclusive mutable session ownership also applies to native futures. Cloneable
/// controls only fence/query; they cannot invoke, join, or access the raw port.
pub struct LineSession<P: BoundedBytePort> {
    port: Option<P>,
    options: LineOptions,
    clock: Arc<dyn MonotonicClock>,
    control: LineControl,
}
impl<P: BoundedBytePort> LineSession<P> {
    pub fn owned(port: P, options: LineOptions) -> Result<Self> {
        Self::with_clock(port, options, Arc::new(SystemClock(Instant::now())))
    }
    pub fn with_clock(
        port: P,
        options: LineOptions,
        clock: Arc<dyn MonotonicClock>,
    ) -> Result<Self> {
        if let Err(mut failure) = options_valid(options) {
            if let Err(cleanup) = release_port(port, |port| port.close()) {
                failure.provider_error = Some(cleanup);
            }
            return Err(failure);
        }
        Ok(Self {
            port: Some(port),
            options,
            clock,
            control: LineControl::default(),
        })
    }
    pub fn control(&self) -> LineControl {
        self.control.clone()
    }
    pub fn exchange(
        &mut self,
        command: &str,
        timeout: Duration,
        caller: &CancellationFlag,
    ) -> Result<String> {
        request_valid(command, self.options, timeout)?;
        let deadline = Deadline {
            clock: self.clock.as_ref(),
            start: self.clock.now(),
            timeout,
            last: Mutex::new(Duration::ZERO),
        };
        *deadline.last.lock().unwrap_or_else(|p| p.into_inner()) = deadline.start;
        let mut exchange = Exchange::enter(&self.control, caller)?;
        let result = (|| {
            deadline.remaining(&exchange)?;
            exchange.permit(false)?;
            buffered(
                exchange.provider(self.port.as_mut().expect("open port").buffered_byte_count())?,
            )?;
            let request = [command.as_bytes(), b"\n"].concat();
            let mut sent = 0;
            while sent < request.len() {
                let remaining = deadline.remaining(&exchange)?;
                exchange.permit(true)?;
                let count = exchange.provider(
                    self.port
                        .as_mut()
                        .expect("open port")
                        .write(&request[sent..], remaining),
                )?;
                progress(count, request.len() - sent)?;
                deadline.remaining(&exchange)?;
                sent += count;
            }
            let mut frame = Frame::new(self.options.maximum_reply_bytes);
            loop {
                let remaining = deadline.remaining(&exchange)?;
                exchange.permit(true)?;
                let mut byte = [0];
                let count = exchange.provider(
                    self.port
                        .as_mut()
                        .expect("open port")
                        .read(&mut byte, remaining),
                )?;
                progress(count, 1)?;
                deadline.remaining(&exchange)?;
                if frame.accept(byte[0])? {
                    exchange.permit(false)?;
                    buffered(
                        exchange.provider(
                            self.port.as_mut().expect("open port").buffered_byte_count(),
                        )?,
                    )?;
                    let body = frame.body();
                    deadline.remaining(&exchange)?;
                    return Ok(body);
                }
            }
        })();
        exchange.finish(result)
    }
    /// Requires &mut ownership: a live synchronous call cannot be joined by an
    /// alias. Close is resource-only, nonblocking under the port contract.
    pub fn join_close(&mut self) -> PortResult<()> {
        close(&self.control, || {
            self.port
                .take()
                .map(|port| release_port(port, |port| port.close()))
                .unwrap_or(Ok(()))
        })
    }
}
impl<P: BoundedBytePort> Drop for LineSession<P> {
    fn drop(&mut self) {
        let _ = self.join_close();
        if self.control.status().active {
            self.control
                .0
                .lock()
                .unwrap_or_else(|p| p.into_inner())
                .quarantined = true;
            // Safe Rust may forget a future without Drop. Retain an owned port
            // rather than claim terminal/release or destroy an active host.
            if let Some(port) = self.port.take() {
                std::mem::forget(port);
            }
        }
    }
}
fn discard_panic(payload: Box<dyn std::any::Any + Send>) {
    // Do not execute arbitrary panic-payload Drop on this failure path.
    if !payload.is::<String>() && !payload.is::<&'static str>() {
        std::mem::forget(payload);
    }
}
fn caught<T>(call: impl FnOnce() -> PortResult<T>, message: &str) -> PortResult<T> {
    std::panic::catch_unwind(std::panic::AssertUnwindSafe(call)).unwrap_or_else(|payload| {
        discard_panic(payload);
        Err(PortError {
            kind: PortErrorKind::Transport,
            message: message.into(),
        })
    })
}
fn release_port<P>(mut port: P, release: impl FnOnce(&mut P) -> PortResult<()>) -> PortResult<()> {
    let released = caught(|| release(&mut port), "Resource close panicked");
    let destroyed = caught(
        || {
            drop(port);
            Ok(())
        },
        "Resource destruction panicked",
    );
    match (released, destroyed) {
        (Err(mut first), Err(second)) => {
            first.message.push_str("; ");
            first.message.push_str(&second.message);
            Err(first)
        }
        (Err(error), _) | (_, Err(error)) => Err(error),
        _ => Ok(()),
    }
}
fn close(control: &LineControl, release: impl FnOnce() -> PortResult<()>) -> PortResult<()> {
    control.request_close();
    let status = control.status();
    if status.active {
        return Err(PortError {
            kind: PortErrorKind::Transport,
            message: "Exchange has no terminal receipt; resource retained".into(),
        });
    }
    if let Some(result) = status.close_result {
        return result;
    }
    // Exclusive &mut owner ensures one close attempt. Catch unwind so the
    // retained control never advertises successful release after a panic.
    let result = caught(release, "Resource close panicked");
    let mut state = control.0.lock().unwrap_or_else(|p| p.into_inner());
    state.closed = result.is_ok();
    state.quarantined |= result.is_err();
    state.close_result = Some(result.clone());
    result
}
/// A borrowed wrapper never invokes resource close; its exclusive borrow still
/// prevents the caller from accessing the port until the session is dropped.
pub struct BorrowedPort<'a, P: ?Sized>(&'a mut P);
impl<'a, P: ?Sized> BorrowedPort<'a, P> {
    pub fn new(port: &'a mut P) -> Self {
        Self(port)
    }
}
impl<P: BoundedBytePort + ?Sized> BoundedBytePort for BorrowedPort<'_, P> {
    fn buffered_byte_count(&self) -> PortResult<Option<usize>> {
        self.0.buffered_byte_count()
    }
    fn write(&mut self, bytes: &[u8], remaining: Duration) -> PortResult<usize> {
        self.0.write(bytes, remaining)
    }
    fn read(&mut self, bytes: &mut [u8], remaining: Duration) -> PortResult<usize> {
        self.0.read(bytes, remaining)
    }
    fn close(&mut self) -> PortResult<()> {
        Ok(())
    }
}
#[cfg(feature = "async")]
impl<P: AsyncBoundedBytePort + ?Sized> AsyncBoundedBytePort for BorrowedPort<'_, P> {
    fn buffered_byte_count(&self) -> PortResult<Option<usize>> {
        self.0.buffered_byte_count()
    }
    fn write<'a>(
        &'a mut self,
        bytes: &'a [u8],
        remaining: Duration,
        stop: PortStop,
    ) -> PortFuture<'a, usize> {
        self.0.write(bytes, remaining, stop)
    }
    fn read<'a>(
        &'a mut self,
        bytes: &'a mut [u8],
        remaining: Duration,
        stop: PortStop,
    ) -> PortFuture<'a, usize> {
        self.0.read(bytes, remaining, stop)
    }
    fn close(&mut self) -> PortResult<()> {
        Ok(())
    }
}
#[cfg(feature = "async")]
pub struct AsyncLineSession<P: AsyncBoundedBytePort> {
    port: Option<P>,
    options: LineOptions,
    clock: Arc<dyn MonotonicClock>,
    control: LineControl,
}
#[cfg(feature = "async")]
impl<P: AsyncBoundedBytePort> AsyncLineSession<P> {
    pub fn owned(port: P, options: LineOptions) -> Result<Self> {
        Self::with_clock(port, options, Arc::new(SystemClock(Instant::now())))
    }
    pub fn with_clock(
        port: P,
        options: LineOptions,
        clock: Arc<dyn MonotonicClock>,
    ) -> Result<Self> {
        if let Err(mut failure) = options_valid(options) {
            if let Err(cleanup) = release_port(port, |port| port.close()) {
                failure.provider_error = Some(cleanup);
            }
            return Err(failure);
        }
        Ok(Self {
            port: Some(port),
            options,
            clock,
            control: LineControl::default(),
        })
    }
    pub fn control(&self) -> LineControl {
        self.control.clone()
    }
    pub async fn exchange(
        &mut self,
        command: &str,
        timeout: Duration,
        caller: &CancellationFlag,
    ) -> Result<String> {
        request_valid(command, self.options, timeout)?;
        let deadline = Deadline {
            clock: self.clock.as_ref(),
            start: self.clock.now(),
            timeout,
            last: Mutex::new(Duration::ZERO),
        };
        *deadline.last.lock().unwrap_or_else(|p| p.into_inner()) = deadline.start;
        let mut exchange = Exchange::enter(&self.control, caller)?;
        let result = async {
            deadline.remaining(&exchange)?;
            exchange.permit(false)?;
            buffered(
                exchange.provider(self.port.as_mut().expect("open port").buffered_byte_count())?,
            )?;
            let request = [command.as_bytes(), b"\n"].concat();
            let mut sent = 0;
            while sent < request.len() {
                let remaining = deadline.remaining(&exchange)?;
                exchange.permit(true)?;
                let transfer = self
                    .port
                    .as_mut()
                    .expect("open port")
                    .write(&request[sent..], remaining, exchange.stop.clone())
                    .await;
                let count = exchange.provider(transfer)?;
                progress(count, request.len() - sent)?;
                deadline.remaining(&exchange)?;
                sent += count;
            }
            let mut frame = Frame::new(self.options.maximum_reply_bytes);
            loop {
                let remaining = deadline.remaining(&exchange)?;
                exchange.permit(true)?;
                let mut byte = [0];
                let transfer = self
                    .port
                    .as_mut()
                    .expect("open port")
                    .read(&mut byte, remaining, exchange.stop.clone())
                    .await;
                let count = exchange.provider(transfer)?;
                progress(count, 1)?;
                deadline.remaining(&exchange)?;
                if frame.accept(byte[0])? {
                    exchange.permit(false)?;
                    buffered(
                        exchange.provider(
                            self.port.as_mut().expect("open port").buffered_byte_count(),
                        )?,
                    )?;
                    let body = frame.body();
                    deadline.remaining(&exchange)?;
                    return Ok(body);
                }
            }
        }
        .await;
        exchange.finish(result)
    }
    /// Native future must first be completed/dropped, proving host-access drain
    /// under AsyncBoundedBytePort's contract. No async runtime is needed to close.
    pub fn join_close(&mut self) -> PortResult<()> {
        close(&self.control, || {
            self.port
                .take()
                .map(|port| release_port(port, |port| port.close()))
                .unwrap_or(Ok(()))
        })
    }
}
#[cfg(feature = "async")]
impl<P: AsyncBoundedBytePort> Drop for AsyncLineSession<P> {
    fn drop(&mut self) {
        let _ = self.join_close();
        if self.control.status().active {
            self.control
                .0
                .lock()
                .unwrap_or_else(|p| p.into_inner())
                .quarantined = true;
            // Safe Rust may forget a future without Drop. Retain an owned port
            // rather than claim terminal/release or destroy an active host.
            if let Some(port) = self.port.take() {
                std::mem::forget(port);
            }
        }
    }
}
