use super::*;
use crate::attachment::{AmbientScope, OwnedAttachment};
use instrument_api::cancellation::CancellationFlag;
use std::sync::{atomic::AtomicU64, Condvar};

static GENERATION: AtomicU64 = AtomicU64::new(1);
static JOB: AtomicU64 = AtomicU64::new(1);
pub(super) fn next_generation() -> u64 {
    GENERATION.fetch_add(1, Ordering::Relaxed)
}
/// Actual actor-terminal evidence. Backend admission is not wire dispatch.
/// A retained successful value and caller cancellation are independent facts.
#[derive(Clone, Debug)]
pub struct WorkerInvocationReceipt<T> {
    pub generation: u64,
    pub job_id: u64,
    pub runtime_admission_attempted: bool,
    pub backend_started: bool,
    pub result: Result<T>,
    pub value_validated: bool,
    pub provider_terminal: bool,
    pub caller_cancellation: bool,
    pub driver_reported_cancelled_before_dispatch: bool,
    pub recovery_required: bool,
    pub deadline_before_dispatch: bool,
    pub admission_refused_before_dispatch: bool,
    /// The request committed at backend invocation. Preparation alone leaves this empty.
    pub actual_request: Option<CatalogRequest>,
    /// Host authority disposal/observation fault, separate from the actual provider result.
    pub observation_failure: Option<DriverError>,
}

/// Terminal host bookkeeping evidence for an attached catalog invocation.
#[derive(Clone, Debug, Default)]
pub struct WorkerAttachmentOutcome {
    /// The original host entry failure, if entry was attempted and failed.
    pub entry_failure: Option<DriverError>,
    /// Host bookkeeping release failures, independent of the provider outcome.
    pub retirement_failure: Option<DriverError>,
}
struct ReceiptState {
    deadline_expired: bool,
    admission_denied: bool,
    actual_request: Option<CatalogRequest>,
    admission: bool,
    backend_started: bool,
    attachment_outcome: Option<WorkerAttachmentOutcome>,
    terminal: Option<WorkerInvocationReceipt<Value>>,
}
pub(super) struct ReceiptCell {
    state: Mutex<ReceiptState>,
    deadline: Mutex<Option<InvocationDeadline>>,
    attachment: Mutex<Option<OwnedAttachment>>,
    control: Arc<WorkerControl>,
    caller: CancellationFlag,
    cancel: CancellationFlag,
    changed: tokio::sync::Notify,
    sync_changed: Condvar,
    job_id: u64,
}
impl ReceiptCell {
    fn new(
        control: Arc<WorkerControl>,
        caller: CancellationFlag,
        deadline: Option<InvocationDeadline>,
        attachment: Option<OwnedAttachment>,
    ) -> Arc<Self> {
        Arc::new(Self {
            state: Mutex::new(ReceiptState {
                deadline_expired: false,
                admission_denied: false,
                actual_request: None,
                admission: false,
                backend_started: false,
                attachment_outcome: attachment
                    .as_ref()
                    .map(|_| WorkerAttachmentOutcome::default()),
                terminal: None,
            }),
            deadline: Mutex::new(deadline),
            attachment: Mutex::new(attachment),
            control,
            caller,
            cancel: CancellationFlag::default(),
            changed: tokio::sync::Notify::new(),
            sync_changed: Condvar::new(),
            job_id: JOB.fetch_add(1, Ordering::Relaxed),
        })
    }
    pub(super) fn take_attachment(&self) -> Option<OwnedAttachment> {
        self.attachment
            .lock()
            .unwrap_or_else(|p| p.into_inner())
            .take()
    }
    pub(super) fn record_attachment(
        &self,
        entry: Option<DriverError>,
        retirement: Option<DriverError>,
    ) {
        let mut state = self.state.lock().unwrap_or_else(|p| p.into_inner());
        state.attachment_outcome = Some(WorkerAttachmentOutcome {
            entry_failure: entry,
            retirement_failure: retirement,
        });
    }
    pub(super) fn take_deadline(&self) -> Option<InvocationDeadline> {
        self.deadline
            .lock()
            .unwrap_or_else(|p| p.into_inner())
            .take()
    }
    pub(super) fn prepare(
        &self,
        deadline: &mut InvocationDeadline,
        request: CatalogRequest,
        final_attached: bool,
    ) -> Result<CatalogRequest> {
        let decision = if final_attached {
            deadline.finish_preparing(request)
        } else {
            deadline.prepare(request)
        };
        let mut state = self.state.lock().unwrap_or_else(|p| p.into_inner());
        state.deadline_expired = decision.expired;
        state.admission_denied = decision.denied;
        decision.request
    }
    pub(super) fn cancel(&self) {
        self.cancel.cancel();
    }
    pub(super) fn stop_requested(&self) -> bool {
        self.caller.is_cancelled() || self.cancel.is_cancelled()
    }
    pub(super) fn started(&self, request: CatalogRequest) {
        let mut state = self.state.lock().unwrap_or_else(|p| p.into_inner());
        state.actual_request = Some(request);
        state.backend_started = true;
    }
    pub(super) fn is_complete(&self) -> bool {
        self.state
            .lock()
            .unwrap_or_else(|p| p.into_inner())
            .terminal
            .is_some()
    }
    pub(super) fn finish(&self, result: Result<Value>, driver_proof: bool) {
        self.finish_observed(result, driver_proof, None);
    }
    pub(super) fn finish_observed(
        &self,
        result: Result<Value>,
        driver_proof: bool,
        mut observation_failure: Option<DriverError>,
    ) {
        // Every terminal path, including queued cancellation/teardown, releases
        // unused host deadline/admission authority BEFORE any receipt/wake lock.
        if let Some(mut deadline) = self.take_deadline() {
            deadline.retire(&mut observation_failure);
        }
        let mut unused_attachment_failure = None;
        if let Some(mut attachment) = self.take_attachment() {
            attachment.retire(&mut unused_attachment_failure);
        }
        let mut state = self.state.lock().unwrap_or_else(|p| p.into_inner());
        if state.terminal.is_some() {
            return;
        }
        if let Some(failure) = unused_attachment_failure {
            state.attachment_outcome = Some(WorkerAttachmentOutcome {
                entry_failure: None,
                retirement_failure: Some(failure),
            });
        }
        state.terminal = Some(WorkerInvocationReceipt {
            observation_failure,
            deadline_before_dispatch: state.deadline_expired,
            admission_refused_before_dispatch: state.admission_denied,
            actual_request: state.actual_request.clone(),
            generation: self.control.generation,
            job_id: self.job_id,
            runtime_admission_attempted: state.admission,
            backend_started: state.backend_started,
            value_validated: state.backend_started && result.is_ok(),
            result,
            provider_terminal: true,
            caller_cancellation: self.stop_requested(),
            driver_reported_cancelled_before_dispatch: state.backend_started && driver_proof,
            recovery_required: self.control.common.recovery.load(Ordering::Acquire),
        });
        drop(state);
        self.sync_changed.notify_all();
        contain_cleanup_panic(|| self.changed.notify_waiters()); // individual targets are protected too
    }
    fn snapshot(&self) -> Option<WorkerInvocationReceipt<Value>> {
        self.state
            .lock()
            .unwrap_or_else(|p| p.into_inner())
            .terminal
            .clone()
    }
    async fn wait(&self) -> Result<WorkerInvocationReceipt<Value>> {
        self.control.reentry()?;
        let _wait = invocation::begin_wait(&self.control.common.owner)?;
        loop {
            let changed = self.changed.notified();
            tokio::pin!(changed);
            changed.as_mut().enable();
            if let Some(value) = self.snapshot() {
                return Ok(value);
            }
            std::future::poll_fn(|cx| {
                let waker = protected_waker(cx.waker());
                changed
                    .as_mut()
                    .poll(&mut std::task::Context::from_waker(&waker))
            })
            .await;
        }
    }
    fn wait_sync(&self, controlling_ambient: bool) -> Result<WorkerInvocationReceipt<Value>> {
        self.control.reentry()?;
        let _wait = invocation::begin_wait(&self.control.common.owner)?;
        let mut caller_failure = None;
        loop {
            // User stop probes execute on their calling thread, outside all actor
            // and receipt gates. Stop asks the actor to drain; never return early.
            if controlling_ambient && caller_failure.is_none() {
                if let Err(failure) = instrument_api::cancellation::check(false) {
                    self.cancel.cancel();
                    if !matches!(
                        failure.kind,
                        ErrorKind::CancelledBeforeDispatch | ErrorKind::Cancelled
                    ) {
                        caller_failure.get_or_insert(failure);
                    }
                }
            }
            let state = self.state.lock().unwrap_or_else(|p| p.into_inner());
            if let Some(value) = &state.terminal {
                return caller_failure.map_or_else(|| Ok(value.clone()), Err);
            }
            let state = if controlling_ambient {
                self.sync_changed
                    .wait_timeout(state, std::time::Duration::from_millis(2))
                    .unwrap_or_else(|p| p.into_inner())
                    .0
            } else {
                self.sync_changed
                    .wait(state)
                    .unwrap_or_else(|p| p.into_inner())
            };
            drop(state);
        }
    }
}
/// Cloneable observation only. A dropped result waiter does not erase terminal
/// evidence. Retain this in a facade before awaiting a submitted invocation.
#[derive(Clone)]
pub struct WorkerCatalogReceipt {
    cell: Arc<ReceiptCell>,
}
impl WorkerCatalogReceipt {
    pub fn generation(&self) -> u64 {
        self.cell.control.generation
    }
    pub fn job_id(&self) -> u64 {
        self.cell.job_id
    }
    pub fn try_terminal(&self) -> Option<WorkerInvocationReceipt<CatalogReply>> {
        self.cell.snapshot().map(catalog_receipt)
    }
    pub async fn terminal(&self) -> Result<WorkerInvocationReceipt<CatalogReply>> {
        self.cell.wait().await.map(catalog_receipt)
    }
    pub fn terminal_sync(&self) -> Result<WorkerInvocationReceipt<CatalogReply>> {
        self.cell.wait_sync(false).map(catalog_receipt)
    }
    /// Returns bookkeeping evidence after an attached operation settles.
    /// Pending and unattached invocations return `None`.
    pub fn attachment_outcome(&self) -> Option<WorkerAttachmentOutcome> {
        let state = self.cell.state.lock().unwrap_or_else(|p| p.into_inner());
        state.terminal.as_ref()?;
        state.attachment_outcome.clone()
    }
}
fn catalog_receipt(
    receipt: WorkerInvocationReceipt<Value>,
) -> WorkerInvocationReceipt<CatalogReply> {
    let result = receipt.result.and_then(|value| match value {
        Value::Catalog(reply) => Ok(reply),
        _ => Err(error(
            ErrorKind::DriverContractViolation,
            "invalid catalog terminal value",
        )),
    });
    WorkerInvocationReceipt {
        observation_failure: receipt.observation_failure,
        deadline_before_dispatch: receipt.deadline_before_dispatch,
        admission_refused_before_dispatch: receipt.admission_refused_before_dispatch,
        actual_request: receipt.actual_request,
        generation: receipt.generation,
        job_id: receipt.job_id,
        runtime_admission_attempted: receipt.runtime_admission_attempted,
        backend_started: receipt.backend_started,
        value_validated: receipt.value_validated && result.is_ok(),
        result,
        provider_terminal: receipt.provider_terminal,
        caller_cancellation: receipt.caller_cancellation,
        driver_reported_cancelled_before_dispatch: receipt
            .driver_reported_cancelled_before_dispatch,
        recovery_required: receipt.recovery_required,
    }
}
/// Explicit stop control and retained receipt. Drop requests cooperative stop;
/// it never completes the receipt or claims the bounded SDK call has ended.
pub struct WorkerCatalogInvocation {
    receipt: WorkerCatalogReceipt,
}
impl WorkerCatalogInvocation {
    pub fn receipt(&self) -> WorkerCatalogReceipt {
        self.receipt.clone()
    }
    pub fn cancel(&self) {
        self.receipt.cell.cancel.cancel();
    }
    pub async fn terminal(&self) -> Result<WorkerInvocationReceipt<CatalogReply>> {
        self.receipt.terminal().await
    }
    /// The owning invocation observes this controlling caller's ambient SDK stop
    /// cooperatively and retains ownership until actual terminal. A cloned
    /// WorkerCatalogReceipt remains passive. To gate actor admission on ambient
    /// stop, submit with start_invoke_blocking_with_deadline; attaching this wait
    /// after async submission cannot retroactively control an admitted job.
    pub fn terminal_sync(&self) -> Result<WorkerInvocationReceipt<CatalogReply>> {
        self.receipt.cell.wait_sync(true).map(catalog_receipt)
    }
}
impl Drop for WorkerCatalogInvocation {
    fn drop(&mut self) {
        if !self.receipt.cell.is_complete() {
            self.cancel();
        }
    }
}
impl WorkerDeviceHandle {
    /// Submits a typed request without a cancelable terminal-wait shortcut.
    /// Validation/reentry failures are local errors before a job exists.
    pub fn start_invoke(
        &self,
        request: CatalogRequest,
        caller: CancellationFlag,
    ) -> Result<WorkerCatalogInvocation> {
        self.start_invoke_with_deadline(request, caller, None)
    }
    /// Optional actor-time deadline; all terminal facts remain available after caller stop.
    pub fn start_invoke_with_deadline(
        &self,
        request: CatalogRequest,
        caller: CancellationFlag,
        deadline: Option<InvocationDeadline>,
    ) -> Result<WorkerCatalogInvocation> {
        self.start_invoke_controlled(request, caller, deadline, None, None)
    }
    /// Submits an unattached blocking invocation with the current pure ambient stop authority
    /// captured before enqueue. The actor checks it before backend admission;
    /// passive receipt observers never acquire control over cancellation.
    pub fn start_invoke_blocking_with_deadline(
        &self,
        request: CatalogRequest,
        caller: CancellationFlag,
        deadline: Option<InvocationDeadline>,
    ) -> Result<WorkerCatalogInvocation> {
        self.start_invoke_controlled(
            request,
            caller,
            deadline,
            Some(instrument_api::cancellation::capture()),
            None,
        )
    }
    /// Submit a Worker invocation with an actor-owned host attachment.
    /// An attached, bounded sweep-complete request requires an explicit timeout.
    /// Use the supplied cancellation flag or invocation handle to stop admission.
    /// The actor does not capture an ambient stop callback for attached submissions.
    pub fn start_invoke_attached(
        &self,
        request: CatalogRequest,
        caller: CancellationFlag,
        deadline: Option<InvocationDeadline>,
        attachment: Box<dyn CatalogInvocationAttachment>,
    ) -> Result<WorkerCatalogInvocation> {
        self.start_invoke_controlled(
            request,
            caller,
            deadline,
            None,
            Some(OwnedAttachment::new(attachment)),
        )
    }
    fn start_invoke_controlled(
        &self,
        request: CatalogRequest,
        caller: CancellationFlag,
        deadline: Option<InvocationDeadline>,
        ambient: Option<instrument_api::cancellation::CancellationSnapshot>,
        attachment: Option<OwnedAttachment>,
    ) -> Result<WorkerCatalogInvocation> {
        let _shadow = AmbientScope::shadow();
        request.validate()?;
        if attachment.is_some()
            && deadline.is_some()
            && matches!(
                request,
                CatalogRequest::SpectrumAnalyzerReadSweepComplete {
                    timeout_seconds: None
                }
            )
        {
            return Err(error(
                ErrorKind::InvalidArgument,
                "an attached sweep-complete deadline requires an explicit timeout",
            ));
        }
        self.client.control.reentry()?;
        let cell = ReceiptCell::new(self.client.control.clone(), caller, deadline, attachment);
        let invocation = WorkerCatalogInvocation {
            receipt: WorkerCatalogReceipt { cell: cell.clone() },
        };
        if cell.stop_requested() {
            cell.finish(
                Err(error(
                    ErrorKind::CancelledBeforeDispatch,
                    "canceled before runtime admission",
                )),
                false,
            );
        } else {
            cell.state
                .lock()
                .unwrap_or_else(|p| p.into_inner())
                .admission = true;
            if let Err(failure) = self.enqueue_with_stop(
                Action::Catalog(Box::new(request)),
                Reply::Receipt,
                Arc::new(Mutex::new(Stage::Queued)),
                Some(cell.clone()),
                ambient,
            ) {
                cell.finish(Err(failure), false);
            }
        }
        Ok(invocation)
    }
    pub async fn invoke_and_drain(
        &self,
        request: CatalogRequest,
        caller: CancellationFlag,
    ) -> Result<WorkerInvocationReceipt<CatalogReply>> {
        self.client.control.reentry()?;
        let _wait = invocation::begin_wait(&self.client.control.common.owner)?;
        self.start_invoke(request, caller)?.terminal().await
    }
}

impl WorkerDeviceHandle {
    pub async fn invoke_and_drain_with_deadline(
        &self,
        request: CatalogRequest,
        caller: CancellationFlag,
        deadline: InvocationDeadline,
    ) -> Result<WorkerInvocationReceipt<CatalogReply>> {
        let _wait = self.begin_close_join()?;
        self.start_invoke_with_deadline(request, caller, Some(deadline))?
            .terminal()
            .await
    }
}
