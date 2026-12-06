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
/// Plan preparation, Begin, predicates and decoders must perform no hidden I/O;
/// Begin and leading predicates may stage scratch only, not commit owned state.
/// Express physical access in steps so dispatch and recovery policy stay accurate.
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
    /// Some protocols require external resynchronization instead of host-directed recovery.
    fn can_recover(&self) -> bool {
        true
    }
    fn is_recovery(&self, request: &CatalogRequest) -> bool {
        matches!(
            request,
            CatalogRequest::DeviceClear | CatalogRequest::AbortAndReset
        )
    }
    /// Budget starts after admission; an in-flight bounded transfer may overshoot.
    fn operation_budget(&self, _request: &CatalogRequest) -> Result<Option<Duration>> {
        Ok(None)
    }
    fn first_mutation(&mut self, _request: &CatalogRequest) {}
    fn initial_reply(&self, _request: &CatalogRequest) -> CatalogReply {
        CatalogReply::Unit
    }
    fn invalidate(&mut self) {}
    fn begin(&mut self, _request: &CatalogRequest) {}
    fn commit(&mut self, _request: &CatalogRequest) {}
}
fn error(kind: ErrorKind, message: &str) -> DriverError {
    DriverError::new(kind, message)
}
fn dispatched(e: DriverError) -> DriverError {
    if e.kind == ErrorKind::CancelledBeforeDispatch {
        return error(
            ErrorKind::Cancelled,
            "cancelled after an operation mutation or dispatch attempt; explicit recovery required",
        );
    }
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
    budget_start: Instant,
    budget: Option<Duration>,
) -> Result<T> {
    check_budget(budget_start, budget)?;
    instrument_api::cancellation::check(!*healthy)?;
    if !mutated
        && value.as_ref().err().is_some_and(|e| {
            matches!(
                e.kind,
                ErrorKind::InvalidArgument | ErrorKind::UnsupportedOperation
            )
        })
    {
        if !*healthy {
            if let Some(l) = lease.as_mut() {
                l.complete()?;
            }
            if let Err(e) = check_budget(budget_start, budget)
                .and_then(|_| instrument_api::cancellation::check(!*healthy))
            {
                if let Some(l) = lease.as_mut() {
                    l.fail();
                }
                return Err(e);
            }
        }
        *healthy = true;
        return value;
    }
    if *healthy {
        value
    } else {
        value.map_err(dispatched)
    }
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
            Operation::Reset => {
                engine
                    .operations()
                    .contains(&Operation::Catalog(CatalogOperation::Reset))
                    && caps.supports(engine.requirements(CatalogOperation::Reset))
            }
            _ => true,
        })
        .collect()
}
/// Passive initial-state filtering, shared with actual backend operation policy.
/// Does not prepare commands, open a connector, or prove live endpoint support.
pub fn inspect_operations<E: Engine>(
    engine: &E,
    caps: MessageCapabilities,
    required: &BTreeSet<Operation>,
) -> Result<BTreeSet<Operation>> {
    let selected = available(engine, caps);
    if !required.is_subset(&selected) {
        return Err(DriverError::new(
            ErrorKind::UnsupportedOperation,
            "Required operation unavailable under declared capabilities",
        ));
    }
    Ok(selected)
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
            let budget = self.engine.operation_budget(&request)?;
            instrument_api::cancellation::check(false)?;
            let mut transaction = self.io.begin_transaction(recovery)?;
            let context = transaction.as_ref().and_then(|t| t.context());
            let _scope = context.as_ref().map(|c| c.enter());
            let budget_start = Instant::now();
            self.engine.begin(&request);
            let mut reply = self.engine.initial_reply(&request);
            let mut mutated = false;
            for step in steps {
                check_budget(budget_start, budget)?;
                instrument_api::cancellation::check(!self.healthy)?;
                let step = match step {
                    Step::When { condition, step } => {
                        if !decode_guard(
                            self.engine.should_run(&condition),
                            mutated,
                            &mut self.healthy,
                            &mut transaction,
                            budget_start,
                            budget,
                        )? {
                            continue;
                        }
                        *step
                    }
                    step => step,
                };
                if !matches!(&step, Step::Settle(_)) {
                    instrument_api::cancellation::dispatching();
                    self.healthy = false;
                }
                if matches!(
                    &step,
                    Step::Write(_) | Step::MutatingQuery(..) | Step::DeviceClear
                ) {
                    if !mutated {
                        self.engine.first_mutation(&request);
                    }
                    mutated = true;
                }
                check_budget(budget_start, budget)?;
                instrument_api::cancellation::check(!self.healthy)?;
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
                        check_budget(budget_start, budget)?;
                        instrument_api::cancellation::check(true)?;
                        checked(&body, 256, false)?;
                        decode_guard(
                            self.engine.decode(check, &body),
                            mutated,
                            &mut self.healthy,
                            &mut transaction,
                            budget_start,
                            budget,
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
                            {
                                let bytes = self.io.query_bytes(&message, max_bytes + 2)?;
                                check_budget(budget_start, budget)?;
                                instrument_api::cancellation::check(true)?;
                                ascii_eoi(bytes, max_bytes)?
                            }
                        } else {
                            self.io.query_bounded(&message, max_bytes)?
                        };
                        check_budget(budget_start, budget)?;
                        instrument_api::cancellation::check(true)?;
                        checked(&body, max_bytes, multiline)?;
                        decode_guard(
                            self.engine.decode(check, &body),
                            mutated,
                            &mut self.healthy,
                            &mut transaction,
                            budget_start,
                            budget,
                        )?
                    }
                    Step::Raw {
                        message,
                        check,
                        max_bytes,
                    } => {
                        let body = self.io.query_bytes(&message, max_bytes)?;
                        check_budget(budget_start, budget)?;
                        instrument_api::cancellation::check(true)?;
                        if body.is_empty() || body.len() > max_bytes {
                            return Err(error(ErrorKind::Parse, "raw message length invalid"));
                        }
                        decode_guard(
                            self.engine.decode_bytes(check, &body),
                            mutated,
                            &mut self.healthy,
                            &mut transaction,
                            budget_start,
                            budget,
                        )?
                    }
                    Step::ReadStatus { check, timeout } => {
                        let start = Instant::now();
                        let timeout = bounded_remaining(budget_start, budget, timeout)?;
                        if timeout.is_zero() {
                            return Err(error(
                                ErrorKind::Timeout,
                                "status deadline exceeded before transfer",
                            ));
                        }
                        let byte = self.io.read_status_byte(timeout)?;
                        check_budget(budget_start, budget)?;
                        instrument_api::cancellation::check(true)?;
                        if start.elapsed() >= timeout {
                            return Err(error(ErrorKind::Timeout, "late status reply"));
                        }
                        decode_guard(
                            self.engine.decode_bytes(check, &[byte]),
                            mutated,
                            &mut self.healthy,
                            &mut transaction,
                            budget_start,
                            budget,
                        )?
                    }
                    Step::DeviceClear => {
                        self.io.device_clear()?;
                        None
                    }
                    Step::Settle(duration) => {
                        let settling = Instant::now();
                        while settling.elapsed() < duration {
                            check_budget(budget_start, budget)?;
                            instrument_api::cancellation::check(!self.healthy)?;
                            let left = bounded_remaining(
                                budget_start,
                                budget,
                                duration
                                    .saturating_sub(settling.elapsed())
                                    .min(Duration::from_millis(2)),
                            )?;
                            if let Some(lease) = transaction.as_mut() {
                                lease.settle(left)?;
                            } else {
                                cooperative_settle(left, !self.healthy)?;
                            }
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
                            check_budget(budget_start, budget)?;
                            instrument_api::cancellation::check(true)?;
                            let remaining = bounded_remaining(
                                budget_start,
                                budget,
                                timeout.saturating_sub(start.elapsed()),
                            )?;
                            if remaining.is_zero() {
                                return Err(error(
                                    ErrorKind::Timeout,
                                    "status completion deadline exceeded",
                                ));
                            }
                            let status = self.io.read_status_byte(remaining)?;
                            check_budget(budget_start, budget)?;
                            instrument_api::cancellation::check(true)?;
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
                                lease.settle(bounded_remaining(
                                    budget_start,
                                    budget,
                                    timeout
                                        .saturating_sub(start.elapsed())
                                        .min(Duration::from_millis(2)),
                                )?)?;
                            } else {
                                cooperative_settle(
                                    bounded_remaining(
                                        budget_start,
                                        budget,
                                        timeout
                                            .saturating_sub(start.elapsed())
                                            .min(Duration::from_millis(2)),
                                    )?,
                                    true,
                                )?;
                            }
                        }
                        None
                    }
                };
                check_budget(budget_start, budget)?;
                instrument_api::cancellation::check(!self.healthy)?;
                if let Some(value) = decoded {
                    reply = value;
                }
            }
            check_budget(budget_start, budget)?;
            instrument_api::cancellation::check(!self.healthy)?;
            reply.validate(&request)?;
            check_budget(budget_start, budget)?;
            instrument_api::cancellation::check(!self.healthy)?;
            self.healthy = false;
            instrument_api::cancellation::dispatching();
            self.engine.commit(&request);
            if let Err(e) = check_budget(budget_start, budget)
                .and_then(|_| instrument_api::cancellation::check(true))
            {
                self.engine.invalidate();
                return Err(e);
            }
            if let Some(lease) = transaction.as_mut() {
                if let Err(e) = lease.complete() {
                    self.engine.invalidate();
                    return Err(e);
                }
            }
            if let Err(e) = check_budget(budget_start, budget)
                .and_then(|_| instrument_api::cancellation::check(true))
            {
                if let Some(lease) = transaction.as_mut() {
                    lease.fail();
                }
                self.engine.invalidate();
                return Err(e);
            }
            self.healthy = true;
            Ok(reply)
        })();
        result.map_err(|e| if self.healthy { e } else { dispatched(e) })
    }
}
impl<E: Engine> Reset for Device<E> {
    fn reset(&mut self) -> Result<()> {
        CatalogBackend::invoke(self, CatalogRequest::Reset)?.into_unit()
    }
}
impl<E: Engine> DeviceBackend for Device<E> {
    fn reset(&mut self) -> Option<&mut dyn Reset> {
        if self.operations().contains(&Operation::Reset) {
            Some(self)
        } else {
            None
        }
    }
    fn operations(&self) -> BTreeSet<Operation> {
        available(&self.engine, self.io.capabilities())
    }
    fn catalog(&mut self) -> Option<&mut dyn CatalogBackend> {
        Some(self)
    }
    fn recover(&mut self) -> Result<()> {
        if !self.engine.can_recover() {
            return Err(error(
                ErrorKind::SessionNeedsRecovery,
                "external resynchronization and reopen required",
            ));
        }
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
            let budget = self.engine.operation_budget(&request)?;
            instrument_api::cancellation::check(false)?;
            let mut transaction = self.io.begin_transaction(recovery).await?;
            let context = transaction.as_ref().and_then(|t| t.context());
            let result = crate::in_context(context, async {
                let budget_start = Instant::now();
                self.engine.begin(&request);
                let mut reply = self.engine.initial_reply(&request);
                let mut mutated = false;
                for step in steps {
                    check_budget(budget_start, budget)?;
                    instrument_api::cancellation::check(!self.healthy)?;
                    let step = match step {
                        Step::When { condition, step } => {
                            if !decode_guard(
                                self.engine.should_run(&condition),
                                mutated,
                                &mut self.healthy,
                                &mut transaction,
                                budget_start,
                                budget,
                            )? {
                                continue;
                            }
                            *step
                        }
                        step => step,
                    };
                    // Set before await. Dropping a future cannot restore response confidence.
                    if !matches!(&step, Step::Settle(_)) {
                        instrument_api::cancellation::dispatching();
                        self.healthy = false;
                    }
                    if matches!(
                        &step,
                        Step::Write(_) | Step::MutatingQuery(..) | Step::DeviceClear
                    ) {
                        if !mutated {
                            self.engine.first_mutation(&request);
                        }
                        mutated = true;
                    }
                    check_budget(budget_start, budget)?;
                    instrument_api::cancellation::check(!self.healthy)?;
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
                            check_budget(budget_start, budget)?;
                            instrument_api::cancellation::check(true)?;
                            checked(&body, 256, false)?;
                            decode_guard(
                                self.engine.decode(check, &body),
                                mutated,
                                &mut self.healthy,
                                &mut transaction,
                                budget_start,
                                budget,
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
                                {
                                    let bytes =
                                        self.io.query_bytes(&message, max_bytes + 2).await?;
                                    check_budget(budget_start, budget)?;
                                    instrument_api::cancellation::check(true)?;
                                    ascii_eoi(bytes, max_bytes)?
                                }
                            } else {
                                self.io.query_bounded(&message, max_bytes).await?
                            };
                            check_budget(budget_start, budget)?;
                            instrument_api::cancellation::check(true)?;
                            checked(&body, max_bytes, multiline)?;
                            decode_guard(
                                self.engine.decode(check, &body),
                                mutated,
                                &mut self.healthy,
                                &mut transaction,
                                budget_start,
                                budget,
                            )?
                        }
                        Step::Raw {
                            message,
                            check,
                            max_bytes,
                        } => {
                            let body = self.io.query_bytes(&message, max_bytes).await?;
                            check_budget(budget_start, budget)?;
                            instrument_api::cancellation::check(true)?;
                            if body.is_empty() || body.len() > max_bytes {
                                return Err(error(ErrorKind::Parse, "raw message length invalid"));
                            }
                            decode_guard(
                                self.engine.decode_bytes(check, &body),
                                mutated,
                                &mut self.healthy,
                                &mut transaction,
                                budget_start,
                                budget,
                            )?
                        }
                        Step::ReadStatus { check, timeout } => {
                            let start = Instant::now();
                            let timeout = bounded_remaining(budget_start, budget, timeout)?;
                            if timeout.is_zero() {
                                return Err(error(
                                    ErrorKind::Timeout,
                                    "status deadline exceeded before transfer",
                                ));
                            }
                            let byte = self.io.read_status_byte(timeout).await?;
                            check_budget(budget_start, budget)?;
                            if start.elapsed() >= timeout {
                                return Err(error(ErrorKind::Timeout, "late status reply"));
                            }
                            decode_guard(
                                self.engine.decode_bytes(check, &[byte]),
                                mutated,
                                &mut self.healthy,
                                &mut transaction,
                                budget_start,
                                budget,
                            )?
                        }
                        Step::DeviceClear => {
                            self.io.device_clear().await?;
                            None
                        }
                        Step::Settle(duration) => {
                            let settling = Instant::now();
                            while settling.elapsed() < duration {
                                check_budget(budget_start, budget)?;
                                instrument_api::cancellation::check(!self.healthy)?;
                                let left = bounded_remaining(
                                    budget_start,
                                    budget,
                                    duration
                                        .saturating_sub(settling.elapsed())
                                        .min(Duration::from_millis(2)),
                                )?;
                                if let Some(lease) = transaction.as_mut() {
                                    lease.settle_async(left).await?;
                                } else {
                                    crate::wait(left).await;
                                }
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
                                check_budget(budget_start, budget)?;
                                instrument_api::cancellation::check(true)?;
                                let remaining = bounded_remaining(
                                    budget_start,
                                    budget,
                                    timeout.saturating_sub(start.elapsed()),
                                )?;
                                if remaining.is_zero() {
                                    return Err(error(
                                        ErrorKind::Timeout,
                                        "status completion deadline exceeded",
                                    ));
                                }
                                let status = self.io.read_status_byte(remaining).await?;
                                check_budget(budget_start, budget)?;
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
                                    lease
                                        .settle_async(bounded_remaining(
                                            budget_start,
                                            budget,
                                            timeout
                                                .saturating_sub(start.elapsed())
                                                .min(Duration::from_millis(2)),
                                        )?)
                                        .await?;
                                } else {
                                    crate::wait(bounded_remaining(
                                        budget_start,
                                        budget,
                                        timeout
                                            .saturating_sub(start.elapsed())
                                            .min(Duration::from_millis(2)),
                                    )?)
                                    .await;
                                }
                            }
                            None
                        }
                    };
                    check_budget(budget_start, budget)?;
                    instrument_api::cancellation::check(!self.healthy)?;
                    if let Some(value) = decoded {
                        reply = value;
                    }
                }
                check_budget(budget_start, budget)?;
                instrument_api::cancellation::check(!self.healthy)?;
                reply.validate(&request)?;
                check_budget(budget_start, budget)?;
                self.healthy = false;
                instrument_api::cancellation::dispatching();
                self.engine.commit(&request);
                if let Err(e) = check_budget(budget_start, budget) {
                    self.engine.invalidate();
                    return Err(e);
                }
                if let Some(lease) = transaction.as_mut() {
                    if let Err(e) = lease.complete() {
                        self.engine.invalidate();
                        return Err(e);
                    }
                }
                if let Err(e) = check_budget(budget_start, budget) {
                    if let Some(lease) = transaction.as_mut() {
                        lease.fail();
                    }
                    self.engine.invalidate();
                    return Err(e);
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
impl<E: Engine> AsyncReset for AsyncDevice<E> {
    fn reset(&mut self) -> DriverFuture<'_, ()> {
        Box::pin(async move {
            AsyncCatalogBackend::invoke_async(self, CatalogRequest::Reset)
                .await?
                .into_unit()
        })
    }
}
#[cfg(feature = "async")]
impl<E: Engine> AsyncDeviceBackend for AsyncDevice<E> {
    fn provides_dispatch_progress(&self) -> bool {
        true
    }

    fn reset(&mut self) -> Option<&mut dyn AsyncReset> {
        if self.operations().contains(&Operation::Reset) {
            Some(self)
        } else {
            None
        }
    }
    fn operations(&self) -> BTreeSet<Operation> {
        available(&self.engine, self.io.capabilities())
    }
    fn catalog(&mut self) -> Option<&mut dyn AsyncCatalogBackend> {
        Some(self)
    }
    fn recover(&mut self) -> DriverFuture<'_, ()> {
        Box::pin(async move {
            if !self.engine.can_recover() {
                return Err(error(
                    ErrorKind::SessionNeedsRecovery,
                    "external resynchronization and reopen required",
                ));
            }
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

fn check_budget(start: Instant, budget: Option<Duration>) -> Result<()> {
    if budget.is_some_and(|b| start.elapsed() >= b) {
        Err(error(
            ErrorKind::Timeout,
            "operation deadline exceeded; bounded transfer drained",
        ))
    } else {
        Ok(())
    }
}
fn bounded_remaining(
    start: Instant,
    budget: Option<Duration>,
    limit: Duration,
) -> Result<Duration> {
    if let Some(b) = budget {
        let left = b.saturating_sub(start.elapsed());
        if left.is_zero() {
            return Err(error(
                ErrorKind::Timeout,
                "operation deadline exceeded before bounded wait",
            ));
        }
        Ok(limit.min(left))
    } else {
        Ok(limit)
    }
}
fn cooperative_settle(duration: Duration, dispatched: bool) -> Result<()> {
    let start = Instant::now();
    loop {
        instrument_api::cancellation::check(dispatched)?;
        let left = duration.saturating_sub(start.elapsed());
        if left.is_zero() {
            return Ok(());
        }
        std::thread::sleep(left.min(Duration::from_millis(2)));
    }
}
