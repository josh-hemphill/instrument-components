use super::*;
use crate::attachment::AmbientScope;
use std::sync::mpsc;
use std::thread::ThreadId;
use tokio::sync::oneshot;
mod receipts;
pub use receipts::*;
use receipts::{next_generation, ReceiptCell};

async fn protected_reply<T>(
    receiver: oneshot::Receiver<T>,
) -> std::result::Result<T, oneshot::error::RecvError> {
    let mut receiver = Box::pin(receiver);
    std::future::poll_fn(|cx| {
        let waker = protected_waker(cx.waker());
        receiver
            .as_mut()
            .poll(&mut std::task::Context::from_waker(&waker))
    })
    .await
}
impl CatalogExecutor for WorkerDeviceHandle {
    fn invoke(&self, request: CatalogRequest) -> Result<CatalogReply> {
        request.validate()?;
        match self.sync(Action::Catalog(Box::new(request)))? {
            Value::Catalog(v) => Ok(v),
            _ => Err(error(
                ErrorKind::DriverContractViolation,
                "invalid worker reply",
            )),
        }
    }
}
impl instrument_api::catalog::AsyncCatalogExecutor for WorkerDeviceHandle {
    fn invoke_async(&self, request: CatalogRequest) -> DriverFuture<'_, CatalogReply> {
        Box::pin(async move {
            request.validate()?;
            match self
                .asynchronous(Action::Catalog(Box::new(request)))
                .await?
            {
                Value::Catalog(v) => Ok(v),
                _ => Err(error(
                    ErrorKind::DriverContractViolation,
                    "invalid worker reply",
                )),
            }
        })
    }
}

#[cfg(test)]
static BEFORE_DISPATCH: Mutex<Option<Box<dyn FnOnce() + Send>>> = Mutex::new(None);

#[derive(Clone)]
enum Action {
    Catalog(Box<CatalogRequest>),
    Measure(Option<f64>),
    Set(u32, f64),
    Read(u32),
    Output(u32, bool),
    Sense(u32, SenseMode),
    Reset,
    Recover,
}
impl Action {
    fn operation(&self) -> Option<Operation> {
        Some(match self {
            Self::Catalog(r) => Operation::Catalog(r.operation()),
            Self::Measure(_) => Operation::MeasureVoltageDc,
            Self::Set(..) => Operation::SetVoltage,
            Self::Read(_) => Operation::ReadVoltage,
            Self::Output(..) => Operation::OutputEnable,
            Self::Sense(..) => Operation::RemoteSense,
            Self::Reset => Operation::Reset,
            Self::Recover => return None,
        })
    }
}
#[derive(Clone, Debug)]
enum Value {
    Catalog(CatalogReply),
    Unit,
    Measurement(Measurement),
}
enum Reply {
    Receipt,
    Sync(mpsc::Sender<Result<Value>>),
    Async(oneshot::Sender<Result<Value>>),
}
impl Reply {
    fn abandoned(&self) -> bool {
        matches!(self, Self::Async(tx) if tx.is_closed())
    }
    fn send(self, value: Result<Value>) -> bool {
        match self {
            Self::Receipt => true,
            Self::Sync(tx) => tx.send(value).is_ok(),
            Self::Async(tx) => tx.send(value).is_ok(),
        }
    }
}
#[derive(Clone, Copy, PartialEq, Eq)]
enum Stage {
    Queued,
    Running,
    AbandonedQueued,
    AbandonedRunning,
    Completed,
}
struct Job {
    action: Action,
    reply: Option<Reply>,
    receipt: Option<Arc<ReceiptCell>>,
    ancestry: invocation::Snapshot,
    ambient: Option<instrument_api::cancellation::CancellationSnapshot>,
    owner: Arc<WorkerControl>,
    stage: Arc<Mutex<Stage>>,
}
impl Drop for Job {
    fn drop(&mut self) {
        // Teardown can discard a queued captured host probe. Its destructor is
        // foreign code and must finish outside metadata locks before terminal wake.
        let ambient = self.ambient.take();
        let ambient_failure = catch_provider_panic(
            || drop(ambient),
            "unused ambient stop authority cleanup panicked",
        )
        .err();
        if let Some(receipt) = &self.receipt {
            if !receipt.is_complete() {
                let mut stage = self.stage.lock().unwrap_or_else(|p| p.into_inner());
                let running = matches!(*stage, Stage::Running | Stage::AbandonedRunning);
                *stage = Stage::Completed;
                if running {
                    self.owner.common.active.store(false, Ordering::Release);
                    self.owner.common.draining.store(false, Ordering::Release);
                    self.owner.common.recovery.store(true, Ordering::Release);
                }
                drop(stage);
                receipt.finish_observed(
                    Err(error(
                        ErrorKind::DriverContractViolation,
                        "worker terminated before terminal result",
                    )),
                    false,
                    ambient_failure,
                );
            }
        }
    }
}
struct QueuedCount(Arc<WorkerControl>);
impl QueuedCount {
    fn new(control: &Arc<WorkerControl>) -> Self {
        control.common.waiting.fetch_add(1, Ordering::AcqRel);
        Self(control.clone())
    }
}
impl Drop for QueuedCount {
    fn drop(&mut self) {
        self.0.common.waiting.fetch_sub(1, Ordering::AcqRel);
    }
}
struct Command {
    waiting: QueuedCount, // drop count before queued Job's terminal fallback
    kind: CommandKind,
}
enum CommandKind {
    Job(Job),
    Close(bool, invocation::Snapshot),
}
struct WorkerControl {
    generation: u64,
    release: Mutex<BackendReleaseState>,
    common: Control,
    thread: Mutex<Option<ThreadId>>,
}
impl WorkerControl {
    fn reentry(&self) -> Result<()> {
        invocation::reject(&self.common.owner)?;
        if *self.thread.lock().unwrap_or_else(|p| p.into_inner())
            == Some(std::thread::current().id())
        {
            return Err(error(
                ErrorKind::DriverContractViolation,
                "worker backend reentered its handle",
            ));
        }
        Ok(())
    }
    fn check(&self) -> Result<()> {
        self.reentry()?;
        self.common.check()
    }
}
struct Client {
    tx: mpsc::Sender<Command>,
    control: Arc<WorkerControl>,
    operations: BTreeSet<Operation>,
    evidence: MatchEvidence,
}
impl Drop for Client {
    fn drop(&mut self) {
        request_close(&self.tx, &self.control, false);
    }
}
fn request_close(tx: &mpsc::Sender<Command>, control: &Arc<WorkerControl>, shutdown: bool) {
    if control.common.begin_close(shutdown)
        && tx
            .send(Command {
                kind: CommandKind::Close(shutdown, invocation::Snapshot::default()),
                waiting: QueuedCount::new(control),
            })
            .is_err()
    {
        control.common.finish_close(Err(error(
            ErrorKind::DriverContractViolation,
            "worker disconnected",
        )));
    }
}
struct OpenOwner {
    tx: mpsc::Sender<Command>,
    control: Arc<WorkerControl>,
    delivered: bool,
}
impl Drop for OpenOwner {
    fn drop(&mut self) {
        if !self.delivered {
            request_close(&self.tx, &self.control, false);
        }
    }
}
struct ThreadOwner(Arc<WorkerControl>);
impl Drop for ThreadOwner {
    fn drop(&mut self) {
        self.0.common.active.store(false, Ordering::Release);
        self.0.common.draining.store(false, Ordering::Release);
        if self.0.common.lifecycle.load(Ordering::Acquire) != 2 {
            let mut release = self.0.release.lock().unwrap_or_else(|p| p.into_inner());
            release.interrupted = true;
            let detail = release
                .result
                .as_ref()
                .and_then(|result| result.as_ref().err())
                .map(|failure| format!("; resource release failed: {failure}"))
                .unwrap_or_default();
            drop(release);
            self.0.common.finish_close(Err(error(
                ErrorKind::DriverContractViolation,
                format!("worker terminated before close{detail}"),
            )));
        }
    }
}
struct LocalResource(Option<Box<dyn WorkerBackend>>, Arc<WorkerControl>);
impl LocalResource {
    fn release(&mut self) -> Result<()> {
        let Some(backend) = self.0.take() else {
            return self
                .1
                .release
                .lock()
                .unwrap_or_else(|p| p.into_inner())
                .result
                .clone()
                .unwrap_or(Ok(()));
        };
        self.1
            .release
            .lock()
            .unwrap_or_else(|p| p.into_inner())
            .started = true;
        let _context = invocation::enter(&self.1.common.owner);
        let result = release_backend(backend, |backend| backend.close());
        self.1
            .release
            .lock()
            .unwrap_or_else(|p| p.into_inner())
            .result = Some(result.clone());
        result
    }
}
impl Drop for LocalResource {
    fn drop(&mut self) {
        let _ = self.release();
    }
}
struct Abandon {
    stage: Arc<Mutex<Stage>>,
    control: Arc<WorkerControl>,
    done: bool,
}
impl Drop for Abandon {
    fn drop(&mut self) {
        if self.done {
            return;
        }
        let mut stage = self.stage.lock().unwrap_or_else(|p| p.into_inner());
        match *stage {
            Stage::Queued => *stage = Stage::AbandonedQueued,
            Stage::Running => {
                *stage = Stage::AbandonedRunning;
                if self.control.common.lifecycle.load(Ordering::Acquire) != 2 {
                    self.control.common.draining.store(true, Ordering::Release);
                }
            }
            _ => (),
        }
    }
}

/// Both frontends dispatch owned requests to one dedicated thread. A canceled waiter
/// does not stop an SDK call; close may remain pending until that call actually returns.
#[derive(Clone)]
pub struct WorkerDeviceHandle {
    client: Arc<Client>,
}
impl DriverRegistry {
    pub async fn open_worker(
        &self,
        candidate: &Candidate,
        selection: &Selection,
        required: &BTreeSet<Operation>,
        ownership: ConnectionOwnership,
    ) -> Result<WorkerDeviceHandle> {
        let evidence = self.select(candidate, selection)?;
        let registration = &self.registrations[&evidence.driver_id];
        if !registration.modes.contains(&ExecutionMode::WorkerAsync) {
            return Err(error(
                ErrorKind::UnsupportedExecutionMode,
                "worker mode unavailable",
            ));
        }
        if !required.is_subset(&registration.descriptor.operations) {
            return Err(error(
                ErrorKind::UnsupportedOperation,
                "required operation outside envelope",
            ));
        }
        let factory = registration.factory.clone();
        let envelope = registration.descriptor.operations.clone();
        let candidate = candidate.clone();
        let required = required.clone();
        let control = Arc::new(WorkerControl {
            generation: next_generation(),
            release: Mutex::new(BackendReleaseState::default()),
            common: Control::new(),
            thread: Mutex::new(None),
        });
        let (tx, rx) = mpsc::channel();
        let (opened, ready) = oneshot::channel();
        let mut owner = OpenOwner {
            tx: tx.clone(),
            control: control.clone(),
            delivered: false,
        };
        let state = control.clone();
        let opening_ancestry = invocation::capture();
        let _opening_wait = invocation::begin_wait(&control.common.owner)?;
        std::thread::Builder::new()
            .name("instrument-driver".into())
            .spawn(move || {
                let _thread_owner = ThreadOwner(state.clone());
                let receiver = rx;
                *state.thread.lock().unwrap() = Some(std::thread::current().id());
                if state.common.lifecycle.load(Ordering::Acquire) != 0 {
                    let _ = opened.send(Err(error(ErrorKind::SessionClosing, "open abandoned")));
                    state.common.finish_close(Ok(()));
                    return;
                }
                let opening_scope = invocation::enter_with(&state.common.owner, opening_ancestry);
                let outcome = catch_provider_panic(
                    || {
                        factory.open_worker(&OpenContext {
                            candidate: &candidate,
                            ownership,
                            required: &required,
                        })
                    },
                    "worker factory open panicked",
                )
                .and_then(|value| value);
                let mut resource = match outcome {
                    Ok(backend) => LocalResource(Some(backend), state.clone()),
                    Err(e) => {
                        let _ = opened.send(Err(e.clone()));
                        state.common.finish_close(Err(e));
                        return;
                    }
                };
                let backend = resource.0.as_deref_mut().unwrap();
                let validation = catch_provider_panic(
                    || {
                        let operations = backend.operations();
                        validate_support(&operations, &envelope, &required, |o| match o {
                            Operation::Catalog(_) => backend.catalog().is_some(),
                            Operation::MeasureVoltageDc => backend.dmm().is_some(),
                            Operation::SetVoltage
                            | Operation::ReadVoltage
                            | Operation::OutputEnable => backend.psu().is_some(),
                            Operation::RemoteSense => backend.remote_sense().is_some(),
                            Operation::Reset => backend.reset().is_some(),
                            Operation::Shutdown => backend.shutdown().is_some(),
                        })?;
                        Ok(operations)
                    },
                    "worker capability validation panicked",
                )
                .and_then(|value| value);
                let operations = match validation {
                    Ok(operations) => operations,
                    Err(mut e) => {
                        if let Err(cleanup) = resource.release() {
                            e.message.push_str(&format!("; cleanup: {cleanup}"));
                        }
                        let _ = opened.send(Err(e.clone()));
                        state.common.finish_close(Err(e));
                        return;
                    }
                };
                drop(opening_scope);
                if state.common.lifecycle.load(Ordering::Acquire) != 0
                    || opened.send(Ok(operations.clone())).is_err()
                {
                    let result = resource.release();
                    state.common.finish_close(result);
                    return;
                }
                while let Ok(command) = receiver.recv() {
                    let Command { kind, waiting } = command;
                    drop(waiting); // each admission owns exactly one decrement
                    match kind {
                        CommandKind::Close(shutdown, ancestry) => {
                            let close_scope = invocation::enter_with(&state.common.owner, ancestry);
                            let mut failures = Vec::new();
                            let backend = resource.0.as_deref_mut().unwrap();
                            let protocol = catch_provider_panic(
                                || {
                                    if shutdown && !shutdown_supported(&operations) {
                                        failures.push("shutdown disabled".into());
                                    } else if shutdown {
                                        let recovered =
                                            if state.common.recovery.load(Ordering::Acquire) {
                                                match backend.recover() {
                                                    Ok(()) => true,
                                                    Err(e) => {
                                                        failures.push(e.to_string());
                                                        false
                                                    }
                                                }
                                            } else {
                                                true
                                            };
                                        if recovered {
                                            if !operations.contains(&Operation::Shutdown) {
                                                if let Err(e) = (|| {
                                                    backend
                                                        .catalog()
                                                        .ok_or_else(|| {
                                                            error(
                                                                ErrorKind::DriverContractViolation,
                                                                "shutdown catalog removed",
                                                            )
                                                        })?
                                                        .invoke(CatalogRequest::Shutdown)?
                                                        .into_unit()
                                                })(
                                                ) {
                                                    failures.push(e.to_string());
                                                }
                                            } else {
                                                match backend.shutdown() {
                                                    Some(s) => {
                                                        if let Err(e) = s.shutdown() {
                                                            failures.push(e.to_string());
                                                        }
                                                    }
                                                    None => failures
                                                        .push("shutdown accessor removed".into()),
                                                }
                                            }
                                        }
                                    }
                                },
                                "worker protocol shutdown panicked",
                            );
                            if let Err(e) = protocol {
                                failures.push(e.to_string());
                            }
                            if let Err(e) = resource.release() {
                                failures.push(e.to_string());
                            }
                            drop(close_scope);
                            state.common.finish_close(if failures.is_empty() {
                                Ok(())
                            } else {
                                Err(error(ErrorKind::Shutdown, failures.join("; ")))
                            });
                            return;
                        }
                        CommandKind::Job(job) => execute_job(
                            job,
                            resource.0.as_deref_mut().unwrap(),
                            &operations,
                            &state,
                        ),
                    }
                }
                let result = resource.release();
                state.common.finish_close(result);
            })
            .map_err(|e| {
                error(
                    ErrorKind::DriverContractViolation,
                    format!("worker startup: {e}"),
                )
            })?;
        let operations = protected_reply(ready).await.map_err(|_| {
            error(
                ErrorKind::DriverContractViolation,
                "worker open disconnected",
            )
        })??;
        owner.delivered = true;
        Ok(WorkerDeviceHandle {
            client: Arc::new(Client {
                tx,
                control,
                operations,
                evidence,
            }),
        })
    }
}
// This lock is the dispatch/cancellation linearization point for every SDK call,
// including recovery. After dispatch wins, the worker retains ownership to completion.
fn dispatch_allowed(stage: &Mutex<Stage>) -> bool {
    *stage.lock().unwrap_or_else(|p| p.into_inner()) != Stage::AbandonedRunning
}
fn execute_job(
    mut job: Job,
    backend: &mut dyn WorkerBackend,
    operations: &BTreeSet<Operation>,
    state: &WorkerControl,
) {
    let _shadow = AmbientScope::shadow();
    {
        let mut stage = job.stage.lock().unwrap_or_else(|p| p.into_inner());
        if *stage == Stage::AbandonedQueued
            || job.reply.as_ref().unwrap().abandoned()
            || job
                .receipt
                .as_ref()
                .is_some_and(|receipt| receipt.stop_requested())
        {
            *stage = Stage::Completed;
            drop(stage);
            let ambient = job.ambient.take();
            let ambient_failure = catch_provider_panic(
                || drop(ambient),
                "unused ambient stop authority cleanup panicked",
            )
            .err();
            if let Some(receipt) = &job.receipt {
                receipt.finish_observed(
                    Err(error(
                        ErrorKind::CancelledBeforeDispatch,
                        "canceled while queued",
                    )),
                    false,
                    ambient_failure,
                );
            }
            return;
        }
        *stage = Stage::Running;
    }
    state.common.active.store(true, Ordering::Release);
    let provider_scope = invocation::enter_with(&state.common.owner, job.ancestry.clone());
    let ambient = job.ambient.take();
    let cancellation_stage = job.stage.clone();
    let cancellation_receipt = job.receipt.clone();
    let _cancellation = instrument_api::cancellation::Scope::enter(Arc::new(move || {
        // No stage/receipt gate may be held while the host's pure probe runs.
        let abandoned = matches!(
            *cancellation_stage.lock().unwrap_or_else(|p| p.into_inner()),
            Stage::AbandonedQueued | Stage::AbandonedRunning
        );
        let ambient_stopped = ambient.as_ref().is_some_and(|stop| stop.is_cancelled());
        if ambient_stopped {
            if let Some(receipt) = &cancellation_receipt {
                receipt.cancel();
            }
        }
        abandoned
            || ambient_stopped
            || cancellation_receipt
                .as_ref()
                .is_some_and(|receipt| receipt.stop_requested())
    }));
    let explicit_recovery_action = job.action.operation().is_some_and(crate::explicit_recovery);
    let mut dispatched = false;
    let mut inspecting_catalog = false;
    let mut deadline = job
        .receipt
        .as_ref()
        .and_then(|receipt| receipt.take_deadline());
    let mut attachment = job
        .receipt
        .as_ref()
        .and_then(|receipt| receipt.take_attachment());
    let mut frame = None;
    let mut registrar = CatalogInvocationRegistrar::default();
    let mut attachment_entry_failure = None;
    let dispatch = || {
        dispatch_allowed(&job.stage)
            && !job
                .receipt
                .as_ref()
                .is_some_and(|receipt| receipt.stop_requested())
    };
    let mut result = catch_provider_panic(
        || {
            instrument_api::cancellation::check(false)?;
            state.common.check()?;
            #[cfg(test)]
            if let Some(hook) = BEFORE_DISPATCH.lock().unwrap().take() {
                hook();
            }
            if matches!(job.action, Action::Recover) {
                instrument_api::cancellation::check(false)?;
                if state.common.recovery.load(Ordering::Acquire) && dispatch() {
                    dispatched = true;
                    backend.recover()?;
                    state.common.recovery.store(false, Ordering::Release);
                }
                return Ok(Value::Unit);
            }
            if state.common.recovery.load(Ordering::Acquire) && !explicit_recovery_action {
                return Err(error(ErrorKind::SessionNeedsRecovery, "recovery required"));
            }
            if !operations.contains(&job.action.operation().unwrap()) {
                return Err(error(
                    ErrorKind::UnsupportedOperation,
                    "operation unavailable",
                ));
            }
            if let (Action::Catalog(request), Some(receipt)) = (&job.action, &job.receipt) {
                let mut actual = (**request).clone();
                if let Some(deadline) = &mut deadline {
                    actual = receipt.prepare(deadline, actual, false)?;
                }
                instrument_api::cancellation::check(false)?;
                state.common.check()?;
                if let Some(attachment) = &attachment {
                    let entering = frame.insert(CatalogInvocationFrame::new(
                        state.generation,
                        (**request).clone(),
                    ));
                    if let Err(failure) = catch_provider_panic(
                        || attachment.enter(entering, &mut registrar),
                        "invocation attachment entry panicked",
                    )
                    .and_then(|result| result)
                    {
                        let refusal = error(
                            ErrorKind::DriverContractViolation,
                            format!("invocation attachment entry failed: {failure}"),
                        );
                        attachment_entry_failure = Some(failure);
                        return Err(refusal);
                    }
                    instrument_api::cancellation::check(false)?;
                    state.common.check()?;
                }
                inspecting_catalog = true;
                let mut catalog = backend.resolve_catalog().ok_or_else(|| {
                    error(
                        ErrorKind::DriverContractViolation,
                        "catalog capability accessor removed",
                    )
                })?;
                inspecting_catalog = false;
                state.common.check()?; // a capability accessor may request close
                if let Some(deadline) = &mut deadline {
                    actual = receipt.prepare(deadline, actual, attachment.is_some())?;
                }
                if attachment.is_none() {
                    instrument_api::cancellation::check(false)?;
                }
                {
                    let receipt_request = actual.clone();
                    let frame_request = frame.as_ref().map(|_| actual.clone());
                    let _close = state.common.close.lock().unwrap_or_else(|p| p.into_inner());
                    state.common.check()?;
                    let stage = job.stage.lock().unwrap_or_else(|p| p.into_inner());
                    if *stage == Stage::AbandonedRunning || receipt.stop_requested() {
                        return Err(error(
                            ErrorKind::CancelledBeforeDispatch,
                            "canceled before backend admission",
                        ));
                    }
                    if registrar
                        .fence
                        .as_ref()
                        .is_some_and(CatalogInvocationFence::is_revoked)
                    {
                        return Err(error(
                            ErrorKind::InvalidArgument,
                            "invocation attachment revoked before backend admission",
                        ));
                    }
                    if let (Some(frame), Some(request)) = (&frame, frame_request) {
                        frame.commit(request);
                    }
                    dispatched = true;
                    receipt.started(receipt_request);
                }
                let reply = {
                    let _provider = frame.as_ref().map(CatalogInvocationFrame::enter_provider);
                    catalog.invoke(actual.clone())?
                };
                reply.validate(&actual)?;
                return Ok(Value::Catalog(reply));
            }
            // Re-sample the captured controlling caller after all host callbacks
            // and immediately before committing backend admission.
            instrument_api::cancellation::check(false)?;
            state.common.check()?; // a host probe cannot bypass a concurrent close
            if !dispatch() {
                return Err(error(
                    ErrorKind::CancelledBeforeDispatch,
                    "canceled before backend admission",
                ));
            }
            dispatched = true;
            let missing = || {
                error(
                    ErrorKind::DriverContractViolation,
                    "capability accessor removed",
                )
            };
            match job.action.clone() {
                Action::Catalog(request) => {
                    let reply = backend
                        .catalog()
                        .ok_or_else(missing)?
                        .invoke((*request).clone())?;
                    reply.validate(&request)?;
                    Ok(Value::Catalog(reply))
                }
                Action::Measure(range) => backend
                    .dmm()
                    .ok_or_else(missing)?
                    .measure_voltage_dc(range)
                    .and_then(measurement)
                    .map(Value::Measurement),
                Action::Set(channel, value) => backend
                    .psu()
                    .ok_or_else(missing)?
                    .set_voltage(channel, value)
                    .map(|_| Value::Unit),
                Action::Read(channel) => backend
                    .psu()
                    .ok_or_else(missing)?
                    .read_voltage(channel)
                    .and_then(measurement)
                    .map(Value::Measurement),
                Action::Output(channel, value) => backend
                    .psu()
                    .ok_or_else(missing)?
                    .output_enable(channel, value)
                    .map(|_| Value::Unit),
                Action::Sense(channel, mode) => backend
                    .remote_sense()
                    .ok_or_else(missing)?
                    .set_mode(channel, mode)
                    .map(|_| Value::Unit),
                Action::Reset => backend
                    .reset()
                    .ok_or_else(missing)?
                    .reset()
                    .map(|_| Value::Unit),
                Action::Recover => unreachable!(),
            }
        },
        "worker provider invocation panicked",
    )
    .and_then(|value| value);
    if inspecting_catalog {
        // A failed accessor is an uncertain provider contract violation, even
        // though the requested operation itself never began.
        state.common.recovery.store(true, Ordering::Release);
    }
    if let Some(attachment) = &mut attachment {
        if let Some(frame) = &frame {
            frame.revoke();
        }
        let mut retirement_failure = None;
        registrar.retire(&mut retirement_failure);
        attachment.retire(&mut retirement_failure);
        if let Some(receipt) = &job.receipt {
            receipt.record_attachment(attachment_entry_failure, retirement_failure);
        }
    }
    let mut stage = job.stage.lock().unwrap_or_else(|p| p.into_inner());
    // Completed results are committed before delivery. Abandoning an already
    // completed result does not make protocol state uncertain.
    // Preflight lifecycle errors never dispatch. A lifecycle error from a provider
    // after dispatch is uncertain, just like any other dispatched provider failure.
    let retained_success = job.receipt.is_some() && dispatched && result.is_ok();
    if dispatched
        && explicit_recovery_action
        && result.is_ok()
        && (*stage != Stage::AbandonedRunning || retained_success)
    {
        state.common.recovery.store(false, Ordering::Release);
    }
    let before_dispatch = result
        .as_ref()
        .err()
        .is_some_and(|e| e.kind == ErrorKind::CancelledBeforeDispatch);
    let stopped = *stage == Stage::AbandonedRunning
        || job
            .receipt
            .as_ref()
            .is_some_and(|receipt| receipt.stop_requested());
    if dispatched
        && !before_dispatch
        && ((stopped && !retained_success) || result.as_ref().err().map(uncertain).unwrap_or(false))
    {
        state.common.recovery.store(true, Ordering::Release);
    }
    *stage = Stage::Completed;
    state.common.active.store(false, Ordering::Release);
    state.common.draining.store(false, Ordering::Release);
    drop(stage);
    // Drop the captured authority before consumer delivery. Scope removal and
    // foreign probe destructors run outside metadata gates, with panic containment.
    let mut observation_failure = catch_provider_panic(
        || drop(_cancellation),
        "ambient stop authority cleanup panicked",
    )
    .err();
    if let Some(deadline) = &mut deadline {
        deadline.retire(&mut observation_failure);
    }
    drop(provider_scope); // consumer wake must not inherit producer context
    if let Some(receipt) = &job.receipt {
        drop(job.reply.take());
        receipt.finish_observed(result, dispatched && before_dispatch, observation_failure);
    // actual result is retained, not a duplicate bulk array
    } else {
        // Historical non-receipt APIs cannot carry a secondary diagnostic separately.
        // Keep any actual provider error kind; suppress a success if host teardown failed.
        if let Some(failure) = observation_failure {
            result = Err(match result {
                Err(mut primary) => {
                    primary
                        .message
                        .push_str(&format!("; host observation: {failure}"));
                    primary
                }
                Ok(_) => failure,
            });
        }
        if !job.reply.take().unwrap().send(result) && dispatched && !before_dispatch {
            state.common.recovery.store(true, Ordering::Release);
        }
    }
}
impl WorkerDeviceHandle {
    pub fn begin_close_join(&self) -> Result<CloseJoinGuard> {
        self.client.control.reentry()?;
        Ok(CloseJoinGuard {
            _wait: invocation::begin_wait(&self.client.control.common.owner)?,
        })
    }
    pub fn close_outcome_snapshot(&self) -> Option<Result<()>> {
        self.client.control.common.close_outcome_snapshot()
    }
    pub fn resource_release_snapshot(&self) -> ResourceReleaseSnapshot {
        self.client
            .control
            .release
            .lock()
            .unwrap_or_else(|p| p.into_inner())
            .snapshot()
    }
    pub fn request_close(&self, shutdown: bool) {
        request_close(&self.client.tx, &self.client.control, shutdown);
    }

    pub fn evidence(&self) -> &MatchEvidence {
        &self.client.evidence
    }
    pub fn operations(&self) -> &BTreeSet<Operation> {
        &self.client.operations
    }
    pub fn recovery_required(&self) -> bool {
        self.client.control.common.recovery.load(Ordering::Acquire)
    }
    pub fn draining(&self) -> bool {
        self.client.control.common.draining.load(Ordering::Acquire)
    }
    pub fn closing_requested(&self) -> bool {
        self.client.control.common.lifecycle.load(Ordering::Acquire) != 0
    }
    pub fn pending_operations(&self) -> usize {
        self.client.control.common.waiting.load(Ordering::Acquire)
    }
    fn enqueue(
        &self,
        action: Action,
        reply: Reply,
        stage: Arc<Mutex<Stage>>,
        receipt: Option<Arc<ReceiptCell>>,
    ) -> Result<()> {
        self.enqueue_with_stop(action, reply, stage, receipt, None)
    }
    fn enqueue_with_stop(
        &self,
        action: Action,
        reply: Reply,
        stage: Arc<Mutex<Stage>>,
        receipt: Option<Arc<ReceiptCell>>,
        ambient: Option<instrument_api::cancellation::CancellationSnapshot>,
    ) -> Result<()> {
        self.client.control.check()?;
        let command = Command {
            kind: CommandKind::Job(Job {
                action,
                reply: Some(reply),
                receipt,
                ancestry: invocation::capture(),
                ambient,
                owner: self.client.control.clone(),
                stage,
            }),
            waiting: QueuedCount::new(&self.client.control),
        };
        if let Err(unsent) = self.client.tx.send(command) {
            let Command { kind, waiting } = unsent.0;
            drop(waiting);
            if let CommandKind::Job(mut job) = kind {
                let ambient = job.ambient.take();
                let observation_failure = catch_provider_panic(
                    || drop(ambient),
                    "disconnected ambient stop authority cleanup panicked",
                )
                .err();
                if let Some(receipt) = &job.receipt {
                    receipt.finish_observed(
                        Err(error(ErrorKind::SessionClosed, "worker disconnected")),
                        false,
                        observation_failure,
                    );
                }
            }
            return Err(error(ErrorKind::SessionClosed, "worker disconnected"));
        }
        Ok(())
    }
    fn sync(&self, action: Action) -> Result<Value> {
        self.client.control.reentry()?;
        let _wait = invocation::begin_wait(&self.client.control.common.owner)?;
        let (tx, rx) = mpsc::channel();
        self.enqueue_with_stop(
            action,
            Reply::Sync(tx),
            Arc::new(Mutex::new(Stage::Queued)),
            None,
            Some(instrument_api::cancellation::capture()),
        )?;
        rx.recv()
            .map_err(|_| error(ErrorKind::DriverContractViolation, "worker terminated"))?
    }
    async fn asynchronous(&self, action: Action) -> Result<Value> {
        self.client.control.reentry()?;
        let _wait = invocation::begin_wait(&self.client.control.common.owner)?;
        let (tx, rx) = oneshot::channel();
        let stage = Arc::new(Mutex::new(Stage::Queued));
        let mut owner = Abandon {
            stage: stage.clone(),
            control: self.client.control.clone(),
            done: false,
        };
        self.enqueue(action, Reply::Async(tx), stage, None)?;
        let result = protected_reply(rx)
            .await
            .map_err(|_| error(ErrorKind::DriverContractViolation, "worker terminated"))?;
        owner.done = true;
        result
    }
    pub fn measure_voltage_dc(&self, range: Option<f64>) -> Result<Measurement> {
        request_valid(Operation::MeasureVoltageDc, 0, range)?;
        match self.sync(Action::Measure(range))? {
            Value::Measurement(v) => Ok(v),
            _ => unreachable!(),
        }
    }
    pub async fn measure_voltage_dc_async(&self, range: Option<f64>) -> Result<Measurement> {
        request_valid(Operation::MeasureVoltageDc, 0, range)?;
        match self.asynchronous(Action::Measure(range)).await? {
            Value::Measurement(v) => Ok(v),
            _ => unreachable!(),
        }
    }
    pub fn set_voltage(&self, channel: u32, volts: f64) -> Result<()> {
        request_valid(Operation::SetVoltage, channel, Some(volts))?;
        self.sync(Action::Set(channel, volts)).map(|_| ())
    }
    pub async fn set_voltage_async(&self, channel: u32, volts: f64) -> Result<()> {
        request_valid(Operation::SetVoltage, channel, Some(volts))?;
        self.asynchronous(Action::Set(channel, volts))
            .await
            .map(|_| ())
    }
    pub fn read_voltage(&self, channel: u32) -> Result<Measurement> {
        channel_valid(channel)?;
        match self.sync(Action::Read(channel))? {
            Value::Measurement(v) => Ok(v),
            _ => unreachable!(),
        }
    }
    pub async fn read_voltage_async(&self, channel: u32) -> Result<Measurement> {
        channel_valid(channel)?;
        match self.asynchronous(Action::Read(channel)).await? {
            Value::Measurement(v) => Ok(v),
            _ => unreachable!(),
        }
    }
    pub fn output_enable(&self, channel: u32, enabled: bool) -> Result<()> {
        channel_valid(channel)?;
        self.sync(Action::Output(channel, enabled)).map(|_| ())
    }
    pub async fn output_enable_async(&self, channel: u32, enabled: bool) -> Result<()> {
        channel_valid(channel)?;
        self.asynchronous(Action::Output(channel, enabled))
            .await
            .map(|_| ())
    }
    pub async fn reset_async(&self) -> Result<()> {
        self.asynchronous(Action::Reset).await.map(|_| ())
    }
    pub fn reset(&self) -> Result<()> {
        self.sync(Action::Reset).map(|_| ())
    }
    pub async fn set_sense_mode_async(&self, channel: u32, mode: SenseMode) -> Result<()> {
        channel_valid(channel)?;
        self.asynchronous(Action::Sense(channel, mode))
            .await
            .map(|_| ())
    }
    pub fn recover_sync(&self) -> Result<()> {
        self.sync(Action::Recover).map(|_| ())
    }
    pub fn set_sense_mode(&self, channel: u32, mode: SenseMode) -> Result<()> {
        channel_valid(channel)?;
        self.sync(Action::Sense(channel, mode)).map(|_| ())
    }
    pub fn close_sync(&self, shutdown: bool) -> Result<()> {
        self.client.control.reentry()?;
        let _wait = invocation::begin_wait(&self.client.control.common.owner)?;
        if *self.client.control.thread.lock().unwrap() == Some(std::thread::current().id()) {
            return Err(error(ErrorKind::DriverContractViolation, "worker reentry"));
        }
        request_close(&self.client.tx, &self.client.control, shutdown);
        self.client.control.common.wait_close_sync(shutdown)
    }
    pub async fn recover(&self) -> Result<()> {
        self.asynchronous(Action::Recover).await.map(|_| ())
    }
    pub async fn close(&self, shutdown: bool) -> Result<()> {
        self.client.control.reentry()?;
        let _wait = invocation::begin_wait(&self.client.control.common.owner)?;
        if *self.client.control.thread.lock().unwrap() == Some(std::thread::current().id()) {
            return Err(error(ErrorKind::DriverContractViolation, "worker reentry"));
        }
        request_close(&self.client.tx, &self.client.control, shutdown);
        self.client.control.common.wait_close(shutdown).await
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    static SERIAL: Mutex<()> = Mutex::new(());
    struct Backend(Arc<AtomicUsize>);
    impl WorkerBackend for Backend {
        fn operations(&self) -> BTreeSet<Operation> {
            BTreeSet::new()
        }
        fn recover(&mut self) -> Result<()> {
            self.0.fetch_add(1, Ordering::SeqCst);
            Ok(())
        }
        fn close(&mut self) -> Result<()> {
            Ok(())
        }
    }
    struct BlockingBackend {
        calls: Arc<AtomicUsize>,
        drops: Arc<AtomicUsize>,
        started: mpsc::Sender<()>,
        release: mpsc::Receiver<()>,
    }
    impl Drop for BlockingBackend {
        fn drop(&mut self) {
            self.drops.fetch_add(1, Ordering::SeqCst);
        }
    }
    impl WorkerBackend for BlockingBackend {
        fn operations(&self) -> BTreeSet<Operation> {
            BTreeSet::new()
        }
        fn recover(&mut self) -> Result<()> {
            self.calls.fetch_add(1, Ordering::SeqCst);
            self.started.send(()).unwrap();
            self.release
                .recv_timeout(std::time::Duration::from_secs(5))
                .unwrap();
            Ok(())
        }
        fn close(&mut self) -> Result<()> {
            Ok(())
        }
    }
    #[test]
    fn cancellation_after_recovery_dispatch_retains_backend_and_quarantines() {
        let _serial = SERIAL.lock().unwrap();
        let calls = Arc::new(AtomicUsize::new(0));
        let drops = Arc::new(AtomicUsize::new(0));
        let state = Arc::new(WorkerControl {
            generation: next_generation(),
            release: Mutex::new(BackendReleaseState::default()),
            common: Control::new(),
            thread: Mutex::new(None),
        });
        state.common.recovery.store(true, Ordering::Release);
        let stage = Arc::new(Mutex::new(Stage::Queued));
        let (reply, receiver) = oneshot::channel();
        let (started, seen) = mpsc::channel();
        let (release, proceed) = mpsc::channel();
        let owned = state.clone();
        let job_stage = stage.clone();
        let counter = calls.clone();
        let disposal = drops.clone();
        let worker = std::thread::spawn(move || {
            execute_job(
                Job {
                    action: Action::Recover,
                    reply: Some(Reply::Async(reply)),
                    receipt: None,
                    ancestry: invocation::Snapshot::default(),
                    ambient: None,
                    owner: owned.clone(),
                    stage: job_stage,
                },
                &mut BlockingBackend {
                    calls: counter,
                    drops: disposal,
                    started,
                    release: proceed,
                },
                &BTreeSet::new(),
                &owned,
            );
        });
        seen.recv_timeout(std::time::Duration::from_secs(5))
            .unwrap();
        drop(Abandon {
            stage,
            control: state.clone(),
            done: false,
        });
        drop(receiver);
        assert_eq!(calls.load(Ordering::SeqCst), 1);
        assert_eq!(drops.load(Ordering::SeqCst), 0);
        assert!(state.common.draining.load(Ordering::Acquire));
        release.send(()).unwrap();
        worker.join().unwrap();
        assert_eq!(drops.load(Ordering::SeqCst), 1);
        assert!(state.common.recovery.load(Ordering::Acquire));
        assert!(!state.common.draining.load(Ordering::Acquire));
    }
    #[test]
    fn cancellation_before_recovery_dispatch_does_not_call_provider() {
        let _serial = SERIAL.lock().unwrap();
        let calls = Arc::new(AtomicUsize::new(0));
        let state = Arc::new(WorkerControl {
            generation: next_generation(),
            release: Mutex::new(BackendReleaseState::default()),
            common: Control::new(),
            thread: Mutex::new(None),
        });
        state.common.recovery.store(true, Ordering::Release);
        let stage = Arc::new(Mutex::new(Stage::Queued));
        let (reply, receiver) = oneshot::channel();
        let (checked, seen) = mpsc::channel();
        let (release, proceed) = mpsc::channel();
        *BEFORE_DISPATCH.lock().unwrap() = Some(Box::new(move || {
            checked.send(()).unwrap();
            proceed.recv().unwrap();
        }));
        let owned = state.clone();
        let job_stage = stage.clone();
        let counter = calls.clone();
        let worker = std::thread::spawn(move || {
            execute_job(
                Job {
                    action: Action::Recover,
                    reply: Some(Reply::Async(reply)),
                    receipt: None,
                    ancestry: invocation::Snapshot::default(),
                    ambient: None,
                    owner: owned.clone(),
                    stage: job_stage,
                },
                &mut Backend(counter),
                &BTreeSet::new(),
                &owned,
            );
        });
        seen.recv().unwrap();
        drop(Abandon {
            stage,
            control: state.clone(),
            done: false,
        });
        drop(receiver);
        release.send(()).unwrap();
        worker.join().unwrap();
        assert_eq!(calls.load(Ordering::SeqCst), 0);
        assert!(state.common.recovery.load(Ordering::Acquire));
        assert!(!state.common.draining.load(Ordering::Acquire));
    }
    #[test]
    fn admitted_queue_count_survives_receiver_teardown_before_send() {
        let state = Arc::new(WorkerControl {
            generation: next_generation(),
            release: Mutex::new(BackendReleaseState::default()),
            common: Control::new(),
            thread: Mutex::new(None),
        });
        let (tx, rx) = mpsc::channel();
        let (admitted, seen) = mpsc::channel();
        let (resume, proceed) = mpsc::channel();
        let control = state.clone();
        let producer = std::thread::spawn(move || {
            let waiting = QueuedCount::new(&control);
            admitted.send(()).unwrap();
            proceed
                .recv_timeout(std::time::Duration::from_secs(5))
                .unwrap();
            let unsent = tx.send(Command {
                waiting,
                kind: CommandKind::Close(false, invocation::Snapshot::default()),
            });
            assert!(unsent.is_err());
        });
        seen.recv_timeout(std::time::Duration::from_secs(5))
            .unwrap();
        assert_eq!(state.common.waiting.load(Ordering::Acquire), 1);
        drop(rx);
        drop(ThreadOwner(state.clone())); // must not reset another admission's counter
        assert_eq!(state.common.waiting.load(Ordering::Acquire), 1);
        resume.send(()).unwrap();
        producer.join().unwrap();
        assert_eq!(state.common.waiting.load(Ordering::Acquire), 0);
    }
}
