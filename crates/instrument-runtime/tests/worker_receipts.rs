#![cfg(feature = "async")]
use instrument_api::{
    cancellation::CancellationFlag,
    catalog::{CatalogOperation, CatalogReply, CatalogRequest, LocalCatalogBackend},
    *,
};
use instrument_runtime::*;
use std::{
    collections::BTreeSet,
    sync::{
        atomic::{AtomicBool, AtomicUsize, Ordering},
        mpsc, Arc, Mutex,
    },
    time::Duration,
};
struct Trace {
    calls: AtomicUsize,
    closes: AtomicUsize,
    close_panic: AtomicBool,
    drop_panic: AtomicBool,
    block: AtomicBool,
    block_catalog: AtomicBool,
    catalog_checks: AtomicUsize,
    catalog_mode: AtomicUsize,
    mode: AtomicUsize,
    actual_request: Mutex<Option<CatalogRequest>>,
    invocation_frame: Mutex<Option<CatalogInvocationFrame>>,
    started: mpsc::Sender<()>,
    release: Mutex<mpsc::Receiver<()>>,
}
struct Backend(Arc<Trace>);
impl LocalCatalogBackend for Backend {
    fn invoke(&mut self, request: CatalogRequest) -> Result<CatalogReply> {
        let sweep_complete = matches!(
            request,
            CatalogRequest::SpectrumAnalyzerReadSweepComplete { .. }
        );
        *self.0.actual_request.lock().unwrap() = Some(request);
        *self.0.invocation_frame.lock().unwrap() = CatalogInvocationFrame::current();
        self.0.calls.fetch_add(1, Ordering::SeqCst);
        self.0.started.send(()).unwrap();
        if self.0.block.load(Ordering::Acquire) {
            self.0
                .release
                .lock()
                .unwrap()
                .recv_timeout(Duration::from_secs(5))
                .unwrap();
        }
        match self.0.mode.load(Ordering::Acquire) {
            1 => Err(DriverError::new(
                ErrorKind::CancelledBeforeDispatch,
                "actual provider admission proof",
            )),
            2 => Err(DriverError::new(ErrorKind::Transport, "provider failure")),
            3 => Ok(CatalogReply::Boolean(true)),
            4 => panic!("provider invocation panicked"),
            5 => Err(DriverError::new(
                ErrorKind::InvalidArgument,
                "actual provider argument failure",
            )),
            _ if sweep_complete => Ok(CatalogReply::Boolean(true)),
            _ => Ok(CatalogReply::Unit),
        }
    }
}
impl Backend {
    fn resolve_catalog(&mut self) -> Option<&mut Self> {
        self.0.catalog_checks.fetch_add(1, Ordering::SeqCst);
        if self.0.block_catalog.swap(false, Ordering::AcqRel) {
            self.0.started.send(()).unwrap();
            self.0
                .release
                .lock()
                .unwrap()
                .recv_timeout(Duration::from_secs(5))
                .unwrap();
        }
        match self.0.catalog_mode.load(Ordering::Acquire) {
            1 => None,
            2 => panic!("catalog accessor panicked"),
            _ => Some(self),
        }
    }
    fn close_fixture(&mut self) -> Result<()> {
        self.0.closes.fetch_add(1, Ordering::SeqCst);
        assert!(
            !self.0.close_panic.load(Ordering::Acquire),
            "injected worker close panic"
        );
        Ok(())
    }
}
impl WorkerBackend for Backend {
    fn operations(&self) -> BTreeSet<Operation> {
        receipt_operations()
    }
    fn catalog(&mut self) -> Option<&mut dyn LocalCatalogBackend> {
        self.resolve_catalog().map(|catalog| catalog as _)
    }
    fn close(&mut self) -> Result<()> {
        self.close_fixture()
    }
}
impl instrument_api::catalog::CatalogBackend for Backend {
    fn invoke(&mut self, request: CatalogRequest) -> Result<CatalogReply> {
        LocalCatalogBackend::invoke(self, request)
    }
}
impl DeviceBackend for Backend {
    fn operations(&self) -> BTreeSet<Operation> {
        receipt_operations()
    }
    fn catalog(&mut self) -> Option<&mut dyn instrument_api::catalog::CatalogBackend> {
        self.resolve_catalog().map(|catalog| catalog as _)
    }
    fn close(&mut self) -> Result<()> {
        self.close_fixture()
    }
}
impl Drop for Backend {
    fn drop(&mut self) {
        assert!(
            !self.0.drop_panic.load(Ordering::Acquire),
            "injected worker destructor panic"
        );
    }
}
struct Factory(Arc<Trace>);

fn receipt_operations() -> BTreeSet<Operation> {
    [
        Operation::Catalog(CatalogOperation::SwitchOpenAll),
        Operation::Catalog(CatalogOperation::SpectrumAnalyzerReadSweepComplete),
        Operation::Catalog(CatalogOperation::SpectrumAnalyzerWaitOpcWithTimeout),
    ]
    .into_iter()
    .collect()
}

impl DriverFactory for Factory {
    fn descriptor(&self) -> DriverDescriptor {
        DriverDescriptor {
            id: "test.receipts".into(),
            contract_major: CONTRACT_MAJOR,
            rules: vec![MatchRule::ExactIdentity {
                scheme: "test".into(),
                manufacturer: "Example".into(),
                model: "RECEIPTS".into(),
            }],
            operations: receipt_operations(),
        }
    }
    fn execution_modes(&self) -> BTreeSet<ExecutionMode> {
        [ExecutionMode::WorkerAsync].into_iter().collect()
    }
    fn open_worker(&self, _: &OpenContext<'_>) -> Result<Box<dyn WorkerBackend>> {
        Ok(Box::new(Backend(self.0.clone())))
    }
}

struct SyncFactory(Arc<Trace>);
impl DriverFactory for SyncFactory {
    fn descriptor(&self) -> DriverDescriptor {
        Factory(self.0.clone()).descriptor()
    }
    fn execution_modes(&self) -> BTreeSet<ExecutionMode> {
        [ExecutionMode::Sync, ExecutionMode::WorkerAsync]
            .into_iter()
            .collect()
    }
    fn open(&self, _: &OpenContext<'_>) -> Result<Box<dyn DeviceBackend>> {
        Ok(Box::new(Backend(self.0.clone())))
    }
}

type Fixture = (
    tokio::runtime::Runtime,
    WorkerDeviceHandle,
    Arc<Trace>,
    mpsc::Receiver<()>,
    mpsc::Sender<()>,
);

fn fixture(block: bool) -> Fixture {
    setup_fixture(block, false)
}

fn setup_fixture(block: bool, adapt_sync: bool) -> Fixture {
    let runtime = tokio::runtime::Builder::new_current_thread()
        .build()
        .unwrap();
    let (started, seen) = mpsc::channel();
    let (release, proceed) = mpsc::channel();
    let trace = Arc::new(Trace {
        calls: AtomicUsize::new(0),
        closes: AtomicUsize::new(0),
        close_panic: AtomicBool::new(false),
        drop_panic: AtomicBool::new(false),
        block: AtomicBool::new(block),
        block_catalog: AtomicBool::new(false),
        catalog_checks: AtomicUsize::new(0),
        catalog_mode: AtomicUsize::new(0),
        mode: AtomicUsize::new(0),
        actual_request: Mutex::new(None),
        invocation_frame: Mutex::new(None),
        started,
        release: Mutex::new(proceed),
    });
    let factory: Arc<dyn DriverFactory> = if adapt_sync {
        Arc::new(SyncFactory(trace.clone()))
    } else {
        Arc::new(Factory(trace.clone()))
    };
    let registry = DriverRegistry::new([factory]).unwrap();
    let candidate = Candidate {
        endpoint: Endpoint {
            scheme: "test".into(),
            address: "receipts".into(),
        },
        identity: Identity::default(),
    };
    let selection = Selection {
        driver_id: Some("test.receipts".into()),
        ..Default::default()
    };
    let handle = runtime
        .block_on(registry.open_worker(
            &candidate,
            &selection,
            &BTreeSet::new(),
            ConnectionOwnership::Owned,
        ))
        .unwrap();
    (runtime, handle, trace, seen, release)
}

struct TestAttachment<F>(F);

impl<F> CatalogInvocationAttachment for TestAttachment<F>
where
    F: Fn(&CatalogInvocationFrame, &mut CatalogInvocationRegistrar) -> Result<()> + Send + Sync,
{
    fn enter(
        &self,
        frame: &CatalogInvocationFrame,
        registrar: &mut CatalogInvocationRegistrar,
    ) -> Result<()> {
        (self.0)(frame, registrar)
    }
}

#[test]
fn attached_host_bookkeeping_retires_after_the_worker_operation() {
    let (_runtime, handle, trace, provider_entered, release_provider) = fixture(true);
    let retired = Arc::new(AtomicUsize::new(0));
    let (entered, attached_frame) = mpsc::channel();
    let attachment = TestAttachment({
        let retired = retired.clone();
        move |frame: &CatalogInvocationFrame, registrar: &mut CatalogInvocationRegistrar| {
            assert!(!frame.is_active());
            assert_eq!(frame.submitted_request(), &CatalogRequest::SwitchOpenAll);
            assert!(frame.actual_request().is_none());
            entered.send(frame.clone()).unwrap();
            let frame = frame.clone();
            let retired = retired.clone();
            registrar.register(move || {
                assert!(!frame.is_active());
                retired.fetch_add(1, Ordering::Release);
                Ok(())
            });
            Ok(())
        }
    });
    let invocation = handle
        .start_invoke_attached(
            CatalogRequest::SwitchOpenAll,
            CancellationFlag::default(),
            None,
            Box::new(attachment),
        )
        .unwrap();
    let frame = attached_frame.recv_timeout(Duration::from_secs(5)).unwrap();
    provider_entered
        .recv_timeout(Duration::from_secs(5))
        .unwrap();
    assert_eq!(retired.load(Ordering::Acquire), 0);
    assert!(invocation.receipt().attachment_outcome().is_none());
    assert!(frame.is_active());
    assert!(frame.same_invocation(trace.invocation_frame.lock().unwrap().as_ref().unwrap()));
    assert_eq!(frame.actual_request(), Some(&CatalogRequest::SwitchOpenAll));

    release_provider.send(()).unwrap();
    let outcome = invocation.receipt().terminal_sync().unwrap();
    assert_eq!(outcome.result.unwrap(), CatalogReply::Unit);
    assert!(outcome.provider_terminal && outcome.value_validated);
    let attachment = invocation.receipt().attachment_outcome().unwrap();
    assert!(attachment.entry_failure.is_none() && attachment.retirement_failure.is_none());
    assert!(!frame.is_active());
    assert_eq!(retired.load(Ordering::Acquire), 1);
    handle.close_sync(false).unwrap();
}

#[test]
fn canceling_before_attachment_entry_settles_retires_bookkeeping_without_calling_the_driver() {
    let (_runtime, handle, trace, _provider_entered, _release_provider) = fixture(false);
    let caller = CancellationFlag::default();
    let retired = Arc::new(AtomicUsize::new(0));
    let (entry_ready, host_entered) = mpsc::channel();
    let (release_host, entry_release) = mpsc::channel();
    let entry_release = Mutex::new(entry_release);
    let attachment = TestAttachment({
        let retired = retired.clone();
        move |_frame: &CatalogInvocationFrame, registrar: &mut CatalogInvocationRegistrar| {
            let retired = retired.clone();
            registrar.register(move || {
                retired.fetch_add(1, Ordering::Release);
                Ok(())
            });
            entry_ready.send(()).unwrap();
            entry_release
                .lock()
                .unwrap()
                .recv_timeout(Duration::from_secs(5))
                .unwrap();
            Ok(())
        }
    });
    let invocation = handle
        .start_invoke_attached(
            CatalogRequest::SwitchOpenAll,
            caller.clone(),
            None,
            Box::new(attachment),
        )
        .unwrap();
    host_entered.recv_timeout(Duration::from_secs(5)).unwrap();
    caller.cancel();
    release_host.send(()).unwrap();
    let outcome = invocation.receipt().terminal_sync().unwrap();
    assert!(outcome.provider_terminal && outcome.caller_cancellation);
    assert!(!outcome.backend_started && outcome.actual_request.is_none());
    assert_eq!(
        outcome.result.unwrap_err().kind,
        ErrorKind::CancelledBeforeDispatch
    );
    assert_eq!(retired.load(Ordering::Acquire), 1);
    assert_eq!(trace.calls.load(Ordering::Acquire), 0);
    handle.close_sync(false).unwrap();
}

#[test]
fn retiring_an_attachment_preserves_the_completed_provider_result() {
    let (_runtime, handle, _trace, _started, _release) = fixture(false);
    let attachment = TestAttachment(
        |_frame: &CatalogInvocationFrame, registrar: &mut CatalogInvocationRegistrar| {
            registrar.register(|| {
                Err(DriverError::new(
                    ErrorKind::Shutdown,
                    "test bookkeeping release",
                ))
            });
            Ok(())
        },
    );
    let invocation = handle
        .start_invoke_attached(
            CatalogRequest::SwitchOpenAll,
            CancellationFlag::default(),
            None,
            Box::new(attachment),
        )
        .unwrap();
    let outcome = invocation.receipt().terminal_sync().unwrap();
    assert_eq!(outcome.result.unwrap(), CatalogReply::Unit);
    assert!(outcome.value_validated);
    assert_eq!(
        invocation
            .receipt()
            .attachment_outcome()
            .unwrap()
            .retirement_failure
            .unwrap()
            .kind,
        ErrorKind::Shutdown
    );
    handle.close_sync(false).unwrap();
}

#[test]
fn attached_sweep_preserves_the_provider_default_when_there_is_no_deadline() {
    let (_runtime, handle, trace, _started, _release) = fixture(false);
    let request = CatalogRequest::SpectrumAnalyzerReadSweepComplete {
        timeout_seconds: None,
    };
    let attachment = || {
        Box::new(TestAttachment(
            |_frame: &CatalogInvocationFrame, _registrar: &mut CatalogInvocationRegistrar| Ok(()),
        ))
    };
    let deadline = InvocationDeadline::new(
        Arc::new(MutableClock(AtomicUsize::new(1))),
        Duration::ZERO,
        Duration::from_secs(1),
        Duration::ZERO,
    )
    .unwrap();
    let bounded = handle.start_invoke_attached(
        request.clone(),
        CancellationFlag::default(),
        Some(deadline),
        attachment(),
    );
    assert_eq!(bounded.err().unwrap().kind, ErrorKind::InvalidArgument);
    assert_eq!(trace.calls.load(Ordering::Acquire), 0);

    let unbounded = handle
        .start_invoke_attached(
            request.clone(),
            CancellationFlag::default(),
            None,
            attachment(),
        )
        .unwrap();
    let outcome = unbounded.receipt().terminal_sync().unwrap();
    assert_eq!(outcome.result.unwrap(), CatalogReply::Boolean(true));
    assert_eq!(outcome.actual_request, Some(request));
    handle.close_sync(false).unwrap();
}

#[test]
fn revoked_attachment_fence_keeps_the_worker_request_unstarted() {
    let (_runtime, handle, trace, _started, _release) = fixture(false);
    let fence = CatalogInvocationFence::default();
    fence.revoke();
    let attachment = Box::new(TestAttachment(
        move |_frame: &CatalogInvocationFrame, registrar: &mut CatalogInvocationRegistrar| {
            registrar.require_live(fence.clone())
        },
    ));
    let invocation = handle
        .start_invoke_attached(
            CatalogRequest::SwitchOpenAll,
            CancellationFlag::default(),
            None,
            attachment,
        )
        .unwrap();
    let outcome = invocation.receipt().terminal_sync().unwrap();
    assert_eq!(outcome.result.unwrap_err().kind, ErrorKind::InvalidArgument);
    assert!(!outcome.backend_started && outcome.actual_request.is_none());
    assert_eq!(trace.calls.load(Ordering::Acquire), 0);
    handle.close_sync(false).unwrap();
}

#[test]
fn late_success_keeps_result_and_waiter_drop_does_not_erase_drain() {
    let (_runtime, handle, trace, started, release) = fixture(true);
    let caller = CancellationFlag::default();
    let invocation = handle
        .start_invoke(CatalogRequest::SwitchOpenAll, caller.clone())
        .unwrap();
    let receipt = invocation.receipt();
    started.recv_timeout(Duration::from_secs(5)).unwrap();
    caller.cancel();
    drop(invocation);
    assert!(receipt.try_terminal().is_none());
    assert_eq!(trace.closes.load(Ordering::SeqCst), 0);
    release.send(()).unwrap();
    let terminal = receipt.terminal_sync().unwrap();
    assert!(terminal.runtime_admission_attempted);
    assert!(terminal.backend_started);
    assert!(terminal.value_validated);
    assert!(terminal.provider_terminal);
    assert!(terminal.caller_cancellation);
    assert!(!terminal.driver_reported_cancelled_before_dispatch);
    assert!(!terminal.recovery_required); // retained valid outcome remains known after publication stop
    assert_eq!(terminal.result.unwrap(), CatalogReply::Unit);
    handle.close_sync(false).unwrap();
    assert_eq!(trace.closes.load(Ordering::SeqCst), 1);
}
#[test]
fn queued_stop_never_enters_backend_and_receipt_still_finishes() {
    let (_runtime, handle, trace, started, release) = fixture(true);
    let first = handle
        .start_invoke(CatalogRequest::SwitchOpenAll, CancellationFlag::default())
        .unwrap();
    started.recv_timeout(Duration::from_secs(5)).unwrap();
    let caller = CancellationFlag::default();
    let queued = handle
        .start_invoke(CatalogRequest::SwitchOpenAll, caller.clone())
        .unwrap();
    caller.cancel();
    assert!(queued.receipt().try_terminal().is_none());
    release.send(()).unwrap();
    assert!(first.terminal_sync().unwrap().result.is_ok());
    let receipt = queued.terminal_sync().unwrap();
    assert!(!receipt.backend_started);
    assert!(receipt.caller_cancellation);
    assert!(!receipt.driver_reported_cancelled_before_dispatch);
    assert_eq!(
        receipt.result.unwrap_err().kind,
        ErrorKind::CancelledBeforeDispatch
    );
    assert_eq!(trace.calls.load(Ordering::SeqCst), 1);
    handle.close_sync(false).unwrap();
}
#[test]
fn pre_cancel_and_closed_admission_have_distinct_provenance_and_job_ids() {
    let (_runtime, handle, trace, _started, _release) = fixture(false);
    let caller = CancellationFlag::default();
    caller.cancel();
    let local = handle
        .start_invoke(CatalogRequest::SwitchOpenAll, caller)
        .unwrap()
        .terminal_sync()
        .unwrap();
    assert!(!local.runtime_admission_attempted);
    assert!(!local.backend_started);
    assert!(!local.driver_reported_cancelled_before_dispatch);
    assert!(local.provider_terminal);
    handle.close_sync(false).unwrap();
    let closed = handle
        .start_invoke(CatalogRequest::SwitchOpenAll, CancellationFlag::default())
        .unwrap()
        .terminal_sync()
        .unwrap();
    assert!(closed.runtime_admission_attempted);
    assert!(!closed.backend_started);
    assert_eq!(closed.result.unwrap_err().kind, ErrorKind::SessionClosed);
    assert_eq!(closed.generation, local.generation);
    assert_ne!(closed.job_id, local.job_id);
    assert_eq!(trace.calls.load(Ordering::SeqCst), 0);
}
#[test]
fn actual_driver_untouched_proof_is_not_actor_admission_or_validated_value() {
    let (_runtime, handle, trace, _started, _release) = fixture(false);
    trace.mode.store(1, Ordering::Release);
    let receipt = handle
        .start_invoke(CatalogRequest::SwitchOpenAll, CancellationFlag::default())
        .unwrap()
        .terminal_sync()
        .unwrap();
    assert!(receipt.backend_started);
    assert!(receipt.driver_reported_cancelled_before_dispatch);
    assert!(!receipt.value_validated);
    assert!(!receipt.recovery_required);
    assert_eq!(
        receipt.result.unwrap_err().kind,
        ErrorKind::CancelledBeforeDispatch
    );
    handle.close_sync(false).unwrap();
}
#[test]
fn invalid_return_is_not_a_validated_value_and_future_waits_are_real_terminal() {
    let (runtime, handle, trace, _started, _release) = fixture(false);
    trace.mode.store(3, Ordering::Release);
    let receipt = runtime
        .block_on(
            handle.invoke_and_drain(CatalogRequest::SwitchOpenAll, CancellationFlag::default()),
        )
        .unwrap();
    assert!(receipt.backend_started);
    assert!(!receipt.value_validated);
    assert!(receipt.provider_terminal);
    assert!(receipt.recovery_required);
    assert_eq!(
        receipt.result.unwrap_err().kind,
        ErrorKind::DriverContractViolation
    );
    handle.close_sync(false).unwrap();
}
#[test]
fn provider_panic_fulfills_receipt_quarantines_and_still_allows_actual_close() {
    let (_runtime, handle, trace, _started, _release) = fixture(false);
    trace.mode.store(4, Ordering::Release);
    let receipt = handle
        .start_invoke(CatalogRequest::SwitchOpenAll, CancellationFlag::default())
        .unwrap()
        .terminal_sync()
        .unwrap();
    assert!(receipt.provider_terminal);
    assert!(receipt.backend_started);
    assert!(!receipt.value_validated);
    assert!(receipt.recovery_required);
    assert_eq!(
        receipt.result.unwrap_err().kind,
        ErrorKind::DriverContractViolation
    );
    handle.close_sync(false).unwrap();
    assert_eq!(trace.closes.load(Ordering::SeqCst), 1);
}

#[test]
fn worker_close_and_destructor_panics_are_terminal_failure_without_double_unwind() {
    let (_runtime, handle, trace, _started, _release) = fixture(false);
    trace.close_panic.store(true, Ordering::Release);
    trace.drop_panic.store(true, Ordering::Release);
    let first = handle.close_sync(false).unwrap_err();
    assert!(first.message.contains("resource close panicked"));
    assert!(first.message.contains("resource destruction panicked"));
    assert_eq!(first, handle.close_sync(false).unwrap_err());
    let proof = handle.resource_release_snapshot();
    assert!(proof.attempt_started);
    assert!(proof.resource_terminal);
    assert!(proof.release_result.unwrap().is_err());
    assert_eq!(trace.closes.load(Ordering::SeqCst), 1);
}

struct ObserveCancellation(mpsc::Sender<bool>);
impl std::task::Wake for ObserveCancellation {
    fn wake(self: Arc<Self>) {
        self.wake_by_ref();
    }
    fn wake_by_ref(self: &Arc<Self>) {
        self.0
            .send(instrument_api::cancellation::check(false).is_ok())
            .unwrap();
    }
}
#[test]
fn inline_terminal_consumer_does_not_inherit_completed_job_cancellation_scope() {
    use std::future::Future;
    let (_runtime, handle, _, started, release) = fixture(true);
    let caller = CancellationFlag::default();
    let invocation = handle
        .start_invoke(CatalogRequest::SwitchOpenAll, caller.clone())
        .unwrap();
    started.recv_timeout(Duration::from_secs(5)).unwrap();
    let receipt = invocation.receipt();
    let (wake, seen) = mpsc::channel();
    let waker = std::task::Waker::from(Arc::new(ObserveCancellation(wake)));
    let mut waiting = Box::pin(receipt.terminal());
    assert!(waiting
        .as_mut()
        .poll(&mut std::task::Context::from_waker(&waker))
        .is_pending());
    caller.cancel();
    release.send(()).unwrap();
    assert!(seen.recv_timeout(Duration::from_secs(5)).unwrap());
    assert!(receipt.terminal_sync().unwrap().result.is_ok());
    drop(waiting);
    handle.close_sync(false).unwrap();
}

#[test]
fn blocking_submission_captures_ambient_stop_before_queued_actor_admission() {
    let (_runtime, handle, trace, started, release) = fixture(true);
    let first = handle
        .start_invoke(CatalogRequest::SwitchOpenAll, CancellationFlag::default())
        .unwrap();
    started.recv_timeout(Duration::from_secs(5)).unwrap();
    let ambient = CancellationFlag::default();
    let invocation = {
        let _scope = ambient.enter();
        handle
            .start_invoke_blocking_with_deadline(
                CatalogRequest::SwitchOpenAll,
                CancellationFlag::default(),
                None,
            )
            .unwrap()
    };
    let passive = invocation.receipt();
    assert!(passive.try_terminal().is_none());
    ambient.cancel();
    release.send(()).unwrap();
    assert!(first.receipt().terminal_sync().unwrap().result.is_ok());
    // The passive observer cannot relay this ambient authority to the actor.
    let terminal = passive.terminal_sync().unwrap();
    assert_eq!(trace.calls.load(Ordering::Acquire), 1);
    assert!(
        terminal.runtime_admission_attempted
            && terminal.provider_terminal
            && terminal.caller_cancellation
    );
    assert!(
        !terminal.backend_started
            && !terminal.value_validated
            && !terminal.driver_reported_cancelled_before_dispatch
    );
    assert_eq!(
        terminal.result.unwrap_err().kind,
        ErrorKind::CancelledBeforeDispatch
    );
    assert!(!terminal.recovery_required && terminal.actual_request.is_none());
    handle.close_sync(false).unwrap();
    assert_eq!(trace.closes.load(Ordering::Acquire), 1);
}

struct PausedAdmissionClock {
    entered: mpsc::Sender<()>,
    proceed: Mutex<mpsc::Receiver<()>>,
}
impl InvocationClock for PausedAdmissionClock {
    fn now(&self) -> Result<Duration> {
        self.entered.send(()).unwrap();
        self.proceed
            .lock()
            .unwrap()
            .recv_timeout(Duration::from_secs(5))
            .unwrap();
        Ok(Duration::ZERO)
    }
}

struct PausedFinalClock {
    sampled: AtomicBool,
    final_sample: PausedAdmissionClock,
}

impl InvocationClock for PausedFinalClock {
    fn now(&self) -> Result<Duration> {
        if self.sampled.swap(true, Ordering::AcqRel) {
            self.final_sample.now()
        } else {
            Ok(Duration::ZERO)
        }
    }
}

#[test]
fn attached_actor_observes_explicit_cancellation_during_the_final_clock_sample() {
    let (_runtime, handle, trace, _started, _release) = fixture(false);
    let (entered, seen) = mpsc::channel();
    let (proceed, wait) = mpsc::channel();
    let caller = CancellationFlag::default();
    let deadline = InvocationDeadline::new(
        Arc::new(PausedFinalClock {
            sampled: AtomicBool::new(false),
            final_sample: PausedAdmissionClock {
                entered,
                proceed: Mutex::new(wait),
            },
        }),
        Duration::ZERO,
        Duration::from_secs(1),
        Duration::ZERO,
    )
    .unwrap();
    let invocation = handle
        .start_invoke_attached(
            CatalogRequest::SwitchOpenAll,
            caller.clone(),
            Some(deadline),
            Box::new(TestAttachment(
                |_frame: &CatalogInvocationFrame, _registrar: &mut CatalogInvocationRegistrar| {
                    Ok(())
                },
            )),
        )
        .unwrap();

    seen.recv_timeout(Duration::from_secs(5)).unwrap();
    caller.cancel();
    proceed.send(()).unwrap();
    let terminal = invocation.receipt().terminal_sync().unwrap();
    assert_eq!(
        terminal.result.unwrap_err().kind,
        ErrorKind::CancelledBeforeDispatch
    );
    assert!(terminal.caller_cancellation && !terminal.backend_started);
    assert_eq!(trace.calls.load(Ordering::Acquire), 0);
    handle.close_sync(false).unwrap();
}

struct MutableClock(AtomicUsize);
impl InvocationClock for MutableClock {
    fn now(&self) -> Result<Duration> {
        Ok(Duration::from_millis(self.0.load(Ordering::Acquire) as u64))
    }
}

struct RevocableAdmission(AtomicBool);
impl InvocationAdmission for RevocableAdmission {
    fn allow(&self) -> bool {
        !self.0.load(Ordering::Acquire)
    }
}

#[test]
fn held_catalog_accessor_cannot_reuse_prior_admission() {
    check_held_catalog_accessor(false);
}

#[test]
fn held_sync_adapter_catalog_accessor_cannot_reuse_prior_admission() {
    check_held_catalog_accessor(true);
}

fn check_held_catalog_accessor(adapt_sync: bool) {
    for (change, error) in [
        ("expire", ErrorKind::Timeout),
        ("regress", ErrorKind::DriverContractViolation),
        ("revoke", ErrorKind::InvalidArgument),
        ("cancel", ErrorKind::CancelledBeforeDispatch),
        ("close", ErrorKind::SessionClosing),
    ] {
        let (_runtime, handle, trace, entered, release) = setup_fixture(false, adapt_sync);
        let clock = Arc::new(MutableClock(AtomicUsize::new(1)));
        let admission = Arc::new(RevocableAdmission(AtomicBool::new(false)));
        let deadline = InvocationDeadline::new(
            clock.clone(),
            Duration::ZERO,
            Duration::from_millis(10),
            Duration::ZERO,
        )
        .unwrap()
        .with_admission(admission.clone());
        let caller = CancellationFlag::default();
        let catalog_checks_before = trace.catalog_checks.load(Ordering::Acquire);
        trace.block_catalog.store(true, Ordering::Release);
        let invocation = handle
            .start_invoke_blocking_with_deadline(
                CatalogRequest::SwitchOpenAll,
                caller.clone(),
                Some(deadline),
            )
            .unwrap();
        entered.recv_timeout(Duration::from_secs(5)).unwrap();
        match change {
            "expire" => clock.0.store(10, Ordering::Release),
            "regress" => clock.0.store(0, Ordering::Release),
            "revoke" => admission.0.store(true, Ordering::Release),
            "cancel" => caller.cancel(),
            "close" => handle.request_close(false),
            _ => unreachable!(),
        }
        release.send(()).unwrap();

        let outcome = invocation.receipt().terminal_sync().unwrap();
        assert!(outcome.provider_terminal);
        assert!(!outcome.backend_started && !outcome.driver_reported_cancelled_before_dispatch);
        assert!(!outcome.recovery_required && outcome.actual_request.is_none());
        assert_eq!(outcome.deadline_before_dispatch, change == "expire");
        assert_eq!(
            outcome.admission_refused_before_dispatch,
            change == "revoke"
        );
        assert_eq!(outcome.result.unwrap_err().kind, error);
        assert_eq!(trace.calls.load(Ordering::Acquire), 0);
        assert_eq!(
            trace.catalog_checks.load(Ordering::Acquire),
            catalog_checks_before + 1
        );
        handle.close_sync(false).unwrap();
        assert_eq!(trace.closes.load(Ordering::Acquire), 1);
    }
}

#[test]
fn readiness_request_uses_remaining_budget_after_catalog_lookup() {
    check_catalog_budget(false);
}

#[test]
fn readiness_through_sync_adapter_uses_the_exact_borrowed_capability_once() {
    check_catalog_budget(true);
}

fn check_catalog_budget(adapt_sync: bool) {
    let (_runtime, handle, trace, entered, release) = setup_fixture(false, adapt_sync);
    let clock = Arc::new(MutableClock(AtomicUsize::new(1)));
    let deadline = InvocationDeadline::new(
        clock.clone(),
        Duration::ZERO,
        Duration::from_millis(10),
        Duration::ZERO,
    )
    .unwrap();
    let catalog_checks_before = trace.catalog_checks.load(Ordering::Acquire);
    trace.block_catalog.store(true, Ordering::Release);
    let invocation = handle
        .start_invoke_blocking_with_deadline(
            CatalogRequest::SpectrumAnalyzerWaitOpcWithTimeout { seconds: 0.1 },
            CancellationFlag::default(),
            Some(deadline),
        )
        .unwrap();
    entered.recv_timeout(Duration::from_secs(5)).unwrap();
    clock.0.store(8, Ordering::Release);
    release.send(()).unwrap();

    let outcome = invocation.receipt().terminal_sync().unwrap();
    let expected = CatalogRequest::SpectrumAnalyzerWaitOpcWithTimeout { seconds: 0.002 };
    assert!(outcome.backend_started && outcome.provider_terminal && outcome.value_validated);
    assert_eq!(outcome.result.unwrap(), CatalogReply::Unit);
    assert_eq!(outcome.actual_request, Some(expected.clone()));
    assert_eq!(*trace.actual_request.lock().unwrap(), Some(expected));
    assert_eq!(trace.calls.load(Ordering::Acquire), 1);
    assert_eq!(
        trace.catalog_checks.load(Ordering::Acquire),
        catalog_checks_before + 1
    );
    handle.close_sync(false).unwrap();
}

#[test]
fn failed_catalog_accessor_quarantines_without_claiming_backend_start() {
    for mode in [1, 2] {
        let (_runtime, handle, trace, _entered, _release) = fixture(false);
        trace.catalog_mode.store(mode, Ordering::Release);
        let invocation = handle
            .start_invoke(CatalogRequest::SwitchOpenAll, CancellationFlag::default())
            .unwrap();

        let outcome = invocation.receipt().terminal_sync().unwrap();
        assert!(outcome.provider_terminal && outcome.recovery_required);
        assert!(!outcome.backend_started && !outcome.driver_reported_cancelled_before_dispatch);
        assert!(outcome.actual_request.is_none());
        assert_eq!(
            outcome.result.unwrap_err().kind,
            ErrorKind::DriverContractViolation
        );
        assert_eq!(trace.calls.load(Ordering::Acquire), 0);
        handle.close_sync(false).unwrap();
        assert_eq!(trace.closes.load(Ordering::Acquire), 1);
    }
}

struct PanickingAuthority;
impl InvocationClock for PanickingAuthority {
    fn now(&self) -> Result<Duration> {
        Ok(Duration::ZERO)
    }
}
impl InvocationAdmission for PanickingAuthority {
    fn allow(&self) -> bool {
        true
    }
}
impl Drop for PanickingAuthority {
    fn drop(&mut self) {
        panic!("injected deadline authority disposal panic");
    }
}

fn deadline_with_two_faults() -> InvocationDeadline {
    InvocationDeadline::new(
        Arc::new(PanickingAuthority),
        Duration::ZERO,
        Duration::from_secs(1),
        Duration::ZERO,
    )
    .unwrap()
    .with_admission(Arc::new(PanickingAuthority))
}

fn assert_two_authority_faults(outcome: &WorkerInvocationReceipt<CatalogReply>) {
    let observation = outcome.observation_failure.as_ref().unwrap();
    assert_eq!(observation.kind, ErrorKind::DriverContractViolation);
    assert!(observation
        .message
        .contains("deadline clock cleanup panicked"));
    assert!(observation
        .message
        .contains("deadline admission cleanup panicked"));
}

#[test]
fn both_deadline_destruction_faults_preserve_backend_success_and_error() {
    for mode in [0, 5] {
        let (_runtime, handle, trace, _entered, _release) = fixture(false);
        trace.mode.store(mode, Ordering::Release);
        let invocation = handle
            .start_invoke_with_deadline(
                CatalogRequest::SwitchOpenAll,
                CancellationFlag::default(),
                Some(deadline_with_two_faults()),
            )
            .unwrap();
        let outcome = invocation.receipt().terminal_sync().unwrap();
        assert!(outcome.backend_started && outcome.provider_terminal && !outcome.recovery_required);
        assert_two_authority_faults(&outcome);
        if mode == 0 {
            assert_eq!(outcome.result.unwrap(), CatalogReply::Unit);
        } else {
            assert_eq!(
                outcome.result.unwrap_err().message,
                "actual provider argument failure"
            );
        }
        assert_eq!(trace.calls.load(Ordering::Acquire), 1);
        handle.close_sync(false).unwrap();
        assert_eq!(trace.closes.load(Ordering::Acquire), 1);
    }
}

#[test]
fn both_unused_deadline_destruction_faults_preserve_queued_cancel() {
    let (_runtime, handle, trace, started, release) = fixture(true);
    let blocker = handle
        .start_invoke(CatalogRequest::SwitchOpenAll, CancellationFlag::default())
        .unwrap();
    started.recv_timeout(Duration::from_secs(5)).unwrap();
    let caller = CancellationFlag::default();
    let queued = handle
        .start_invoke_with_deadline(
            CatalogRequest::SwitchOpenAll,
            caller.clone(),
            Some(deadline_with_two_faults()),
        )
        .unwrap();
    caller.cancel();
    release.send(()).unwrap();
    assert!(blocker.receipt().terminal_sync().unwrap().result.is_ok());

    let outcome = queued.receipt().terminal_sync().unwrap();
    assert!(outcome.provider_terminal && outcome.caller_cancellation);
    assert!(!outcome.backend_started && !outcome.recovery_required);
    assert_two_authority_faults(&outcome);
    assert_eq!(
        outcome.result.unwrap_err().kind,
        ErrorKind::CancelledBeforeDispatch
    );
    assert_eq!(trace.calls.load(Ordering::Acquire), 1);
    handle.close_sync(false).unwrap();
    assert_eq!(trace.closes.load(Ordering::Acquire), 1);
}

#[test]
fn invalid_submission_contains_both_deadline_destruction_faults_without_a_receipt() {
    let (_runtime, handle, trace, _entered, _release) = fixture(false);
    let request = CatalogRequest::SpectrumAnalyzerWaitOpcWithTimeout { seconds: -1.0 };
    let result = handle.start_invoke_with_deadline(
        request,
        CancellationFlag::default(),
        Some(deadline_with_two_faults()),
    );
    assert_eq!(result.err().unwrap().kind, ErrorKind::InvalidArgument);
    assert_eq!(trace.calls.load(Ordering::Acquire), 0);
    handle.close_sync(false).unwrap();
}

#[test]
fn blocking_actor_resamples_ambient_stop_after_deadline_clock_without_a_waiter_relay() {
    let (_runtime, handle, trace, _started, _release) = fixture(false);
    let (entered, seen) = mpsc::channel();
    let (proceed, wait) = mpsc::channel();
    let deadline = InvocationDeadline::new(
        Arc::new(PausedAdmissionClock {
            entered,
            proceed: Mutex::new(wait),
        }),
        Duration::ZERO,
        Duration::from_secs(1),
        Duration::ZERO,
    )
    .unwrap();
    let ambient = CancellationFlag::default();
    let invocation = {
        let _scope = ambient.enter();
        handle
            .start_invoke_blocking_with_deadline(
                CatalogRequest::SwitchOpenAll,
                CancellationFlag::default(),
                Some(deadline),
            )
            .unwrap()
    };
    seen.recv_timeout(Duration::from_secs(5)).unwrap();
    ambient.cancel();
    proceed.send(()).unwrap();
    let terminal = invocation.receipt().terminal_sync().unwrap();
    assert_eq!(trace.calls.load(Ordering::Acquire), 0);
    assert!(
        terminal.runtime_admission_attempted
            && terminal.provider_terminal
            && terminal.caller_cancellation
    );
    assert!(
        !terminal.backend_started
            && !terminal.value_validated
            && !terminal.driver_reported_cancelled_before_dispatch
            && !terminal.recovery_required
    );
    assert!(terminal.actual_request.is_none());
    assert_eq!(
        terminal.result.unwrap_err().kind,
        ErrorKind::CancelledBeforeDispatch
    );
    handle.close_sync(false).unwrap();
    assert_eq!(trace.closes.load(Ordering::Acquire), 1);
}

#[test]
fn captured_probe_fault_is_local_but_async_submission_and_passive_observation_ignore_ambient() {
    let (_runtime, handle, trace, _started, _release) = fixture(false);
    let probes = Arc::new(AtomicUsize::new(0));
    let observed = probes.clone();
    let _scope = instrument_api::cancellation::Scope::enter(Arc::new(move || {
        observed.fetch_add(1, Ordering::AcqRel);
        panic!("injected pure probe failure")
    }));
    let failed = handle
        .start_invoke_blocking_with_deadline(
            CatalogRequest::SwitchOpenAll,
            CancellationFlag::default(),
            None,
        )
        .unwrap();
    let terminal = failed.receipt().terminal_sync().unwrap();
    assert_eq!(
        terminal.result.unwrap_err().kind,
        ErrorKind::DriverContractViolation
    );
    assert!(
        !terminal.backend_started && !terminal.caller_cancellation && !terminal.recovery_required
    );
    assert_eq!(trace.calls.load(Ordering::Acquire), 0);
    assert_eq!(probes.load(Ordering::Acquire), 1);
    let asynchronous = handle
        .start_invoke(CatalogRequest::SwitchOpenAll, CancellationFlag::default())
        .unwrap();
    assert!(asynchronous
        .receipt()
        .terminal_sync()
        .unwrap()
        .result
        .is_ok());
    assert_eq!(trace.calls.load(Ordering::Acquire), 1);
    assert_eq!(probes.load(Ordering::Acquire), 1);
    drop(_scope);
    handle.close_sync(false).unwrap();
}

#[test]
fn authority_disposal_fault_is_separate_from_actual_provider_success_and_failure() {
    struct DropPanic;
    impl Drop for DropPanic {
        fn drop(&mut self) {
            panic!("injected host authority destructor");
        }
    }
    for mode in [0, 5] {
        let (_runtime, handle, trace, started, release) = fixture(true);
        trace.mode.store(mode, Ordering::Release);
        let invocation = {
            let bomb = DropPanic;
            let _scope = instrument_api::cancellation::Scope::enter(Arc::new(move || {
                std::hint::black_box(&bomb);
                false
            }));
            handle
                .start_invoke_blocking_with_deadline(
                    CatalogRequest::SwitchOpenAll,
                    CancellationFlag::default(),
                    None,
                )
                .unwrap()
        };
        started.recv_timeout(Duration::from_secs(5)).unwrap();
        release.send(()).unwrap();
        let terminal = invocation.receipt().terminal_sync().unwrap();
        assert!(
            terminal.backend_started
                && terminal.provider_terminal
                && !terminal.caller_cancellation
                && !terminal.recovery_required
        );
        assert_eq!(
            terminal.observation_failure.unwrap().kind,
            ErrorKind::DriverContractViolation
        );
        if mode == 0 {
            assert!(terminal.value_validated);
            assert_eq!(terminal.result.unwrap(), CatalogReply::Unit);
        } else {
            assert!(!terminal.value_validated);
            let primary = terminal.result.unwrap_err();
            assert_eq!(primary.kind, ErrorKind::InvalidArgument);
            assert_eq!(primary.message, "actual provider argument failure");
        }
        handle.close_sync(false).unwrap();
        assert_eq!(trace.closes.load(Ordering::Acquire), 1);
    }
}

#[test]
fn queued_stop_retains_actual_disposition_when_host_authority_disposal_panics() {
    struct DropPanic;
    impl Drop for DropPanic {
        fn drop(&mut self) {
            panic!("queued host authority destructor");
        }
    }
    let (_runtime, handle, trace, started, release) = fixture(true);
    let first = handle
        .start_invoke(CatalogRequest::SwitchOpenAll, CancellationFlag::default())
        .unwrap();
    started.recv_timeout(Duration::from_secs(5)).unwrap();
    let stop = CancellationFlag::default();
    let second = {
        let bomb = DropPanic;
        let _scope = instrument_api::cancellation::Scope::enter(Arc::new(move || {
            std::hint::black_box(&bomb);
            false
        }));
        handle
            .start_invoke_blocking_with_deadline(CatalogRequest::SwitchOpenAll, stop.clone(), None)
            .unwrap()
    };
    let passive = second.receipt();
    stop.cancel();
    release.send(()).unwrap();
    assert!(first.receipt().terminal_sync().unwrap().result.is_ok());
    let terminal = passive.terminal_sync().unwrap();
    assert_eq!(trace.calls.load(Ordering::Acquire), 1);
    assert!(
        !terminal.backend_started && terminal.provider_terminal && terminal.caller_cancellation
    );
    assert!(!terminal.recovery_required && terminal.actual_request.is_none());
    handle.close_sync(false).unwrap();
    assert_eq!(trace.closes.load(Ordering::Acquire), 1);
    let result_kind = terminal.result.unwrap_err().kind;
    let observation_kind = terminal.observation_failure.map(|error| error.kind);
    assert_eq!(
        (result_kind, observation_kind),
        (
            ErrorKind::CancelledBeforeDispatch,
            Some(ErrorKind::DriverContractViolation)
        )
    );
}
