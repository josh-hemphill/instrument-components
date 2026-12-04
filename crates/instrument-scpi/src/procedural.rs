//! Reusable complete-message procedural transactions. Command semantics and
//! response decoders belong to external drivers; this module owns host policy.
use crate::{MessageCapabilities, MessageIo, TransactionLease};
use instrument_api::{catalog::*, *};
use std::{
    collections::BTreeSet,
    time::{Duration, Instant},
};

pub enum Step<C> {
    /// One static child, with no nested conditionals; both paths are preflighted.
    When {
        condition: C,
        step: Box<Step<C>>,
    },
    Write(String),
    Query(String, C),
    /// The command changes device state even though it returns a response.
    MutatingQuery(String, C),
    Text {
        message: String,
        check: C,
        max_bytes: usize,
        multiline: bool,
        end_of_message: bool,
    },
    Raw {
        message: String,
        check: C,
        max_bytes: usize,
    },
    ReadStatus {
        check: C,
        timeout: Duration,
    },
    DeviceClear,
    Settle(Duration),
    PollStatus {
        ready_mask: u8,
        error_mask: u8,
        timeout: Duration,
    },
}
pub trait Engine: Send {
    type Check: Send;
    fn operations(&self) -> BTreeSet<Operation>;
    fn prepare(&self, request: &CatalogRequest) -> Result<Vec<Step<Self::Check>>>;
    fn should_run(&self, _condition: &Self::Check) -> Result<bool> {
        Err(error(
            ErrorKind::DriverContractViolation,
            "Conditional plan lacks predicate",
        ))
    }
    fn decode(&self, check: Self::Check, body: &str) -> Result<Option<CatalogReply>>;
    fn decode_bytes(&self, _check: Self::Check, _body: &[u8]) -> Result<Option<CatalogReply>> {
        Err(error(
            ErrorKind::UnsupportedOperation,
            "raw decoder unavailable",
        ))
    }
    fn requirements(&self, op: CatalogOperation) -> MessageCapabilities {
        MessageCapabilities {
            max_body_bytes: if matches!(
                op,
                CatalogOperation::DeviceClear | CatalogOperation::AbortAndReset
            ) {
                0
            } else {
                256
            },
            addressed_clear: matches!(
                op,
                CatalogOperation::DeviceClear | CatalogOperation::AbortAndReset
            ),
            ..Default::default()
        }
    }
    fn is_recovery(&self, request: &CatalogRequest) -> bool {
        matches!(
            request,
            CatalogRequest::DeviceClear | CatalogRequest::AbortAndReset
        )
    }
    fn invalidate(&mut self) {}
    fn begin(&mut self, _request: &CatalogRequest) {}
    fn commit(&mut self, _request: &CatalogRequest) {}
}
fn error(kind: ErrorKind, message: &str) -> DriverError {
    DriverError::new(kind, message)
}
fn dispatched(e: DriverError) -> DriverError {
    if matches!(
        e.kind,
        ErrorKind::InvalidArgument | ErrorKind::UnsupportedOperation
    ) {
        DriverError::new(
            ErrorKind::Device,
            format!(
                "Device-dependent guard or host failure after dispatch; recovery required: {}",
                e.message
            ),
        )
    } else {
        e
    }
}
fn decode_guard<T>(
    value: Result<T>,
    mutated: bool,
    healthy: &mut bool,
    lease: &mut Option<Box<dyn TransactionLease>>,
) -> Result<T> {
    if !mutated
        && value.as_ref().err().is_some_and(|e| {
            matches!(
                e.kind,
                ErrorKind::InvalidArgument | ErrorKind::UnsupportedOperation
            )
        })
    {
        if let Some(l) = lease.as_mut() {
            l.complete()?;
        }
        *healthy = true;
        return value;
    }
    value.map_err(dispatched)
}
fn checked(body: &str, max: usize, multiline: bool) -> Result<()> {
    if body.is_empty()
        || body.len() > max
        || !body.bytes().all(|b| {
            b.is_ascii() && (!b.is_ascii_control() || multiline && matches!(b, b'\r' | b'\n'))
        })
    {
        Err(error(
            ErrorKind::Parse,
            "invalid bounded complete-message body",
        ))
    } else {
        Ok(())
    }
}
fn preflight<C>(steps: &[Step<C>], caps: MessageCapabilities) -> Result<()> {
    if steps.len() > 4096 {
        return Err(error(
            ErrorKind::DriverContractViolation,
            "excessive message plan",
        ));
    }
    for step in steps {
        if let Step::When { step, .. } = step {
            if matches!(step.as_ref(), Step::When { .. }) {
                return Err(error(
                    ErrorKind::DriverContractViolation,
                    "Nested conditional plan",
                ));
            }
            preflight(std::slice::from_ref(step.as_ref()), caps)?;
            continue;
        }
        let message = match step {
            Step::Write(m) | Step::Query(m, _) | Step::MutatingQuery(m, _) => Some(m),
            Step::Text { message, .. } | Step::Raw { message, .. } => Some(message),
            _ => None,
        };
        if message.is_some_and(|m| {
            m.is_empty()
                || m.len() > 65536
                || !m.bytes().all(|b| b.is_ascii() && !b.is_ascii_control())
        }) {
            return Err(error(
                ErrorKind::DriverContractViolation,
                "invalid complete-message plan body",
            ));
        }
        if matches!(step, Step::Text {max_bytes,..} | Step::Raw {max_bytes,..} if *max_bytes == 0 || *max_bytes > 1_000_000)
        {
            return Err(error(
                ErrorKind::DriverContractViolation,
                "Invalid bounded query budget",
            ));
        }
        let required = match step {
            Step::Write(_) => MessageCapabilities {
                max_body_bytes: 0,
                ..Default::default()
            },
            Step::Text {
                max_bytes,
                end_of_message,
                ..
            } => MessageCapabilities {
                max_body_bytes: *max_bytes + if *end_of_message { 2 } else { 0 },
                end_of_message: *end_of_message,
                raw_messages: *end_of_message,
                ..Default::default()
            },
            Step::Raw { max_bytes, .. } => MessageCapabilities {
                max_body_bytes: *max_bytes,
                end_of_message: true,
                raw_messages: true,
                ..Default::default()
            },
            Step::ReadStatus { timeout, .. } => {
                if timeout.is_zero() || *timeout > Duration::from_secs(600) {
                    return Err(error(
                        ErrorKind::InvalidArgument,
                        "status deadline outside0..600s",
                    ));
                }
                MessageCapabilities {
                    max_body_bytes: 0,
                    status_byte: true,
                    ..Default::default()
                }
            }
            Step::DeviceClear => MessageCapabilities {
                max_body_bytes: 0,
                addressed_clear: true,
                ..Default::default()
            },
            Step::PollStatus {
                timeout,
                ready_mask,
                error_mask,
            } => {
                if *ready_mask == 0 || ready_mask & error_mask != 0 {
                    return Err(error(
                        ErrorKind::DriverContractViolation,
                        "invalid status masks",
                    ));
                }
                if timeout.is_zero() || *timeout > Duration::from_secs(600) {
                    return Err(error(
                        ErrorKind::InvalidArgument,
                        "status deadline outside 0..600s",
                    ));
                }
                MessageCapabilities {
                    max_body_bytes: 0,
                    status_byte: true,
                    ..Default::default()
                }
            }
            Step::Settle(d) => {
                if d.is_zero() || *d > Duration::from_secs(60) {
                    return Err(error(
                        ErrorKind::InvalidArgument,
                        "settle interval outside 0..60s",
                    ));
                }
                continue;
            }
            _ => MessageCapabilities::default(),
        };
        if required.max_body_bytes > 1_000_000 || !caps.supports(required) {
            return Err(error(
                ErrorKind::UnsupportedOperation,
                "host lacks operation framing/bounds/status/clear capability",
            ));
        }
    }
    Ok(())
}
fn available<E: Engine>(engine: &E, caps: MessageCapabilities) -> BTreeSet<Operation> {
    engine
        .operations()
        .into_iter()
        .filter(|op| match op {
            Operation::Catalog(c) => caps.supports(engine.requirements(*c)),
            _ => true,
        })
        .collect()
}
pub struct Device<E: Engine> {
    engine: E,
    io: Box<dyn MessageIo>,
    ownership: ConnectionOwnership,
    closed: bool,
    healthy: bool,
}
impl<E: Engine> Device<E> {
    pub fn new(engine: E, io: Box<dyn MessageIo>, ownership: ConnectionOwnership) -> Self {
        Self {
            engine,
            io,
            ownership,
            closed: false,
            healthy: true,
        }
    }
    fn release(&mut self) -> Result<()> {
        if self.closed {
            return Ok(());
        }
        self.closed = true;
        if self.ownership == ConnectionOwnership::Owned {
            self.io.close()
        } else {
            Ok(())
        }
    }
}
impl<E: Engine> Drop for Device<E> {
    fn drop(&mut self) {
        let _ = self.release();
    }
}
impl<E: Engine> CatalogBackend for Device<E> {
    fn invoke(&mut self, request: CatalogRequest) -> Result<CatalogReply> {
        let result = (|| {
            if self.closed {
                return Err(error(ErrorKind::SessionClosed, "resource closed"));
            }
            let recovery = self.engine.is_recovery(&request);
            if !self.healthy && !recovery {
                return Err(error(
                    ErrorKind::SessionNeedsRecovery,
                    "explicit addressed recovery required",
                ));
            }
            if !self.healthy && recovery {
                self.engine.invalidate();
            }
            request.validate()?;
            if !available(&self.engine, self.io.capabilities())
                .contains(&request.operation().runtime_operation())
            {
                return Err(error(
                    ErrorKind::UnsupportedOperation,
                    "operation unavailable on selected host/device",
                ));
            }
            let steps = self.engine.prepare(&request)?;
            if (recovery
                || matches!(
                    request,
                    CatalogRequest::DeviceClear | CatalogRequest::AbortAndReset
                ))
                && !matches!(steps.first(), Some(Step::DeviceClear))
            {
                return Err(error(
                    ErrorKind::DriverContractViolation,
                    "recovery requires an unconditional first addressed clear",
                ));
            }
            preflight(&steps, self.io.capabilities())?;
            let mut transaction = self.io.begin_transaction(recovery)?;
            let context = transaction.as_ref().and_then(|t| t.context());
            let _scope = context.as_ref().map(|c| c.enter());
            self.engine.begin(&request);
            let mut reply = CatalogReply::Unit;
            let mut mutated = false;
            for step in steps {
                let step = match step {
                    Step::When { condition, step } => {
                        if !decode_guard(
                            self.engine.should_run(&condition),
                            mutated,
                            &mut self.healthy,
                            &mut transaction,
                        )? {
                            continue;
                        }
                        *step
                    }
                    step => step,
                };
                if !matches!(&step, Step::Settle(_)) {
                    self.healthy = false;
                }
                if matches!(
                    &step,
                    Step::Write(_) | Step::MutatingQuery(..) | Step::DeviceClear
                ) {
                    mutated = true;
                }
                let decoded = match step {
                    Step::When { .. } => {
                        return Err(error(
                            ErrorKind::DriverContractViolation,
                            "Nested conditional plan",
                        ))
                    }
                    Step::Write(message) => {
                        self.io.write(&message)?;
                        None
                    }
                    Step::Query(message, check) | Step::MutatingQuery(message, check) => {
                        let body = self.io.query_bounded(&message, 256)?;
                        checked(&body, 256, false)?;
                        decode_guard(
                            self.engine.decode(check, &body),
                            mutated,
                            &mut self.healthy,
                            &mut transaction,
                        )?
                    }
                    Step::Text {
                        message,
                        check,
                        max_bytes,
                        multiline,
                        end_of_message,
                    } => {
                        let body = if end_of_message {
                            ascii_eoi(self.io.query_bytes(&message, max_bytes + 2)?, max_bytes)?
                        } else {
                            self.io.query_bounded(&message, max_bytes)?
                        };
                        checked(&body, max_bytes, multiline)?;
                        decode_guard(
                            self.engine.decode(check, &body),
                            mutated,
                            &mut self.healthy,
                            &mut transaction,
                        )?
                    }
                    Step::Raw {
                        message,
                        check,
                        max_bytes,
                    } => {
                        let body = self.io.query_bytes(&message, max_bytes)?;
                        if body.is_empty() || body.len() > max_bytes {
                            return Err(error(ErrorKind::Parse, "raw message length invalid"));
                        }
                        decode_guard(
                            self.engine.decode_bytes(check, &body),
                            mutated,
                            &mut self.healthy,
                            &mut transaction,
                        )?
                    }
                    Step::ReadStatus { check, timeout } => {
                        let start = Instant::now();
                        let byte = self.io.read_status_byte(timeout)?;
                        if start.elapsed() >= timeout {
                            return Err(error(ErrorKind::Timeout, "late status reply"));
                        }
                        decode_guard(
                            self.engine.decode_bytes(check, &[byte]),
                            mutated,
                            &mut self.healthy,
                            &mut transaction,
                        )?
                    }
                    Step::DeviceClear => {
                        self.io.device_clear()?;
                        None
                    }
                    Step::Settle(duration) => {
                        if let Some(lease) = transaction.as_mut() {
                            lease.settle(duration)?;
                        } else {
                            std::thread::sleep(duration);
                        }
                        None
                    }
                    Step::PollStatus {
                        ready_mask,
                        error_mask,
                        timeout,
                    } => {
                        let start = Instant::now();
                        loop {
                            if start.elapsed() >= timeout {
                                return Err(error(
                                    ErrorKind::Timeout,
                                    "status completion deadline exceeded",
                                ));
                            }
                            let remaining = timeout.saturating_sub(start.elapsed());
                            if remaining.is_zero() {
                                return Err(error(
                                    ErrorKind::Timeout,
                                    "status completion deadline exceeded",
                                ));
                            }
                            let status = self.io.read_status_byte(remaining)?;
                            if start.elapsed() >= timeout {
                                return Err(error(ErrorKind::Timeout, "late status reply"));
                            }
                            if status & error_mask != 0 {
                                return Err(error(
                                    ErrorKind::Device,
                                    "device status reports error",
                                ));
                            }
                            if status & ready_mask != 0 {
                                break;
                            }
                            if let Some(lease) = transaction.as_mut() {
                                lease.settle(Duration::from_millis(2))?;
                            } else {
                                std::thread::sleep(Duration::from_millis(2));
                            }
                        }
                        None
                    }
                };
                if let Some(value) = decoded {
                    reply = value;
                }
            }
            reply.validate(&request)?;
            self.healthy = false;
            self.engine.commit(&request);
            if let Some(lease) = transaction.as_mut() {
                if let Err(e) = lease.complete() {
                    self.engine.invalidate();
                    return Err(e);
                }
            }
            self.healthy = true;
            Ok(reply)
        })();
        result.map_err(|e| if self.healthy { e } else { dispatched(e) })
    }
}
impl<E: Engine> DeviceBackend for Device<E> {
    fn operations(&self) -> BTreeSet<Operation> {
        available(&self.engine, self.io.capabilities())
    }
    fn catalog(&mut self) -> Option<&mut dyn CatalogBackend> {
        Some(self)
    }
    fn recover(&mut self) -> Result<()> {
        if self.closed {
            return Err(error(ErrorKind::SessionClosed, "resource closed"));
        }
        self.healthy = false;
        self.engine.invalidate();
        let mut lease = self.io.begin_transaction(true)?;
        let context = lease.as_ref().and_then(|t| t.context());
        let _scope = context.as_ref().map(|c| c.enter());
        self.io.recover()?;
        if let Some(lease) = lease.as_mut() {
            lease.complete()?;
        }
        self.healthy = true;
        Ok(())
    }
    fn close(&mut self) -> Result<()> {
        self.release()
    }
}
#[cfg(feature = "async")]
pub struct AsyncDevice<E: Engine> {
    engine: E,
    io: Box<dyn crate::AsyncMessageIo>,
    ownership: ConnectionOwnership,
    closed: bool,
    healthy: bool,
}
#[cfg(feature = "async")]
impl<E: Engine> AsyncDevice<E> {
    pub fn new(
        engine: E,
        io: Box<dyn crate::AsyncMessageIo>,
        ownership: ConnectionOwnership,
    ) -> Self {
        Self {
            engine,
            io,
            ownership,
            closed: false,
            healthy: true,
        }
    }
    fn release(&mut self) -> Result<()> {
        if self.closed {
            return Ok(());
        }
        self.closed = true;
        if self.ownership == ConnectionOwnership::Owned {
            self.io.close()
        } else {
            Ok(())
        }
    }
}
#[cfg(feature = "async")]
impl<E: Engine> Drop for AsyncDevice<E> {
    fn drop(&mut self) {
        let _ = self.release();
    }
}
#[cfg(feature = "async")]
impl<E: Engine> AsyncCatalogBackend for AsyncDevice<E> {
    fn invoke_async(&mut self, request: CatalogRequest) -> DriverFuture<'_, CatalogReply> {
        Box::pin(async move {
            if self.closed {
                return Err(error(ErrorKind::SessionClosed, "resource closed"));
            }
            let recovery = self.engine.is_recovery(&request);
            if !self.healthy && !recovery {
                return Err(error(
                    ErrorKind::SessionNeedsRecovery,
                    "explicit addressed recovery required",
                ));
            }
            if !self.healthy && recovery {
                self.engine.invalidate();
            }
            request.validate()?;
            if !available(&self.engine, self.io.capabilities())
                .contains(&request.operation().runtime_operation())
            {
                return Err(error(
                    ErrorKind::UnsupportedOperation,
                    "operation unavailable on selected host/device",
                ));
            }
            let steps = self.engine.prepare(&request)?;
            if (recovery
                || matches!(
                    request,
                    CatalogRequest::DeviceClear | CatalogRequest::AbortAndReset
                ))
                && !matches!(steps.first(), Some(Step::DeviceClear))
            {
                return Err(error(
                    ErrorKind::DriverContractViolation,
                    "recovery requires an unconditional first addressed clear",
                ));
            }
            preflight(&steps, self.io.capabilities())?;
            let mut transaction = self.io.begin_transaction(recovery).await?;
            let context = transaction.as_ref().and_then(|t| t.context());
            let result = crate::in_context(context, async {
                self.engine.begin(&request);
                let mut reply = CatalogReply::Unit;
                let mut mutated = false;
                for step in steps {
                    let step = match step {
                        Step::When { condition, step } => {
                            if !decode_guard(
                                self.engine.should_run(&condition),
                                mutated,
                                &mut self.healthy,
                                &mut transaction,
                            )? {
                                continue;
                            }
                            *step
                        }
                        step => step,
                    };
                    // Set before await. Dropping a future cannot restore response confidence.
                    if !matches!(&step, Step::Settle(_)) {
                        self.healthy = false;
                    }
                    if matches!(
                        &step,
                        Step::Write(_) | Step::MutatingQuery(..) | Step::DeviceClear
                    ) {
                        mutated = true;
                    }
                    let decoded = match step {
                        Step::When { .. } => {
                            return Err(error(
                                ErrorKind::DriverContractViolation,
                                "Nested conditional plan",
                            ))
                        }
                        Step::Write(message) => {
                            self.io.write(&message).await?;
                            None
                        }
                        Step::Query(message, check) | Step::MutatingQuery(message, check) => {
                            let body = self.io.query_bounded(&message, 256).await?;
                            checked(&body, 256, false)?;
                            decode_guard(
                                self.engine.decode(check, &body),
                                mutated,
                                &mut self.healthy,
                                &mut transaction,
                            )?
                        }
                        Step::Text {
                            message,
                            check,
                            max_bytes,
                            multiline,
                            end_of_message,
                        } => {
                            let body = if end_of_message {
                                ascii_eoi(
                                    self.io.query_bytes(&message, max_bytes + 2).await?,
                                    max_bytes,
                                )?
                            } else {
                                self.io.query_bounded(&message, max_bytes).await?
                            };
                            checked(&body, max_bytes, multiline)?;
                            decode_guard(
                                self.engine.decode(check, &body),
                                mutated,
                                &mut self.healthy,
                                &mut transaction,
                            )?
                        }
                        Step::Raw {
                            message,
                            check,
                            max_bytes,
                        } => {
                            let body = self.io.query_bytes(&message, max_bytes).await?;
                            if body.is_empty() || body.len() > max_bytes {
                                return Err(error(ErrorKind::Parse, "raw message length invalid"));
                            }
                            decode_guard(
                                self.engine.decode_bytes(check, &body),
                                mutated,
                                &mut self.healthy,
                                &mut transaction,
                            )?
                        }
                        Step::ReadStatus { check, timeout } => {
                            let start = Instant::now();
                            let byte = self.io.read_status_byte(timeout).await?;
                            if start.elapsed() >= timeout {
                                return Err(error(ErrorKind::Timeout, "late status reply"));
                            }
                            decode_guard(
                                self.engine.decode_bytes(check, &[byte]),
                                mutated,
                                &mut self.healthy,
                                &mut transaction,
                            )?
                        }
                        Step::DeviceClear => {
                            self.io.device_clear().await?;
                            None
                        }
                        Step::Settle(duration) => {
                            if let Some(lease) = transaction.as_mut() {
                                lease.settle_async(duration).await?;
                            } else {
                                crate::wait(duration).await;
                            }
                            None
                        }
                        Step::PollStatus {
                            ready_mask,
                            error_mask,
                            timeout,
                        } => {
                            let start = Instant::now();
                            loop {
                                if start.elapsed() >= timeout {
                                    return Err(error(
                                        ErrorKind::Timeout,
                                        "status completion deadline exceeded",
                                    ));
                                }
                                let remaining = timeout.saturating_sub(start.elapsed());
                                if remaining.is_zero() {
                                    return Err(error(
                                        ErrorKind::Timeout,
                                        "status completion deadline exceeded",
                                    ));
                                }
                                let status = self.io.read_status_byte(remaining).await?;
                                if start.elapsed() >= timeout {
                                    return Err(error(ErrorKind::Timeout, "late status reply"));
                                }
                                if status & error_mask != 0 {
                                    return Err(error(
                                        ErrorKind::Device,
                                        "device status reports error",
                                    ));
                                }
                                if status & ready_mask != 0 {
                                    break;
                                }
                                if let Some(lease) = transaction.as_mut() {
                                    lease.settle_async(Duration::from_millis(2)).await?;
                                } else {
                                    crate::wait(Duration::from_millis(2)).await;
                                }
                            }
                            None
                        }
                    };
                    if let Some(value) = decoded {
                        reply = value;
                    }
                }
                reply.validate(&request)?;
                self.healthy = false;
                self.engine.commit(&request);
                if let Some(lease) = transaction.as_mut() {
                    if let Err(e) = lease.complete() {
                        self.engine.invalidate();
                        return Err(e);
                    }
                }
                self.healthy = true;
                Ok(reply)
            })
            .await;
            result.map_err(|e| if self.healthy { e } else { dispatched(e) })
        })
    }
}
#[cfg(feature = "async")]
impl<E: Engine> AsyncDeviceBackend for AsyncDevice<E> {
    fn operations(&self) -> BTreeSet<Operation> {
        available(&self.engine, self.io.capabilities())
    }
    fn catalog(&mut self) -> Option<&mut dyn AsyncCatalogBackend> {
        Some(self)
    }
    fn recover(&mut self) -> DriverFuture<'_, ()> {
        Box::pin(async move {
            if self.closed {
                return Err(error(ErrorKind::SessionClosed, "resource closed"));
            }
            self.healthy = false;
            self.engine.invalidate();
            let mut lease = self.io.begin_transaction(true).await?;
            let context = lease.as_ref().and_then(|t| t.context());
            crate::in_context(context, async {
                self.io.recover().await?;
                if let Some(lease) = lease.as_mut() {
                    lease.complete()?;
                }
                self.healthy = true;
                Ok(())
            })
            .await
        })
    }
    fn close(&mut self) -> Result<()> {
        self.release()
    }
}

fn ascii_eoi(mut body: Vec<u8>, max: usize) -> Result<String> {
    if body.ends_with(b"\r\n") {
        body.truncate(body.len() - 2);
    } else if body.ends_with(b"\n") {
        body.pop();
    }
    if body.len() > max || !body.is_ascii() {
        return Err(error(ErrorKind::Parse, "invalid bounded EOI text"));
    }
    String::from_utf8(body).map_err(|_| error(ErrorKind::Parse, "non-ASCII EOI text"))
}
