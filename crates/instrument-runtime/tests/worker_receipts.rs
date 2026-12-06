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
    mode: AtomicUsize,
    started: mpsc::Sender<()>,
    release: Mutex<mpsc::Receiver<()>>,
}
struct Backend(Arc<Trace>);
impl LocalCatalogBackend for Backend {
    fn invoke(&mut self, _: CatalogRequest) -> Result<CatalogReply> {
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
            _ => Ok(CatalogReply::Unit),
        }
    }
}
impl WorkerBackend for Backend {
    fn operations(&self) -> BTreeSet<Operation> {
        [Operation::Catalog(CatalogOperation::SwitchOpenAll)]
            .into_iter()
            .collect()
    }
    fn catalog(&mut self) -> Option<&mut dyn LocalCatalogBackend> {
        Some(self)
    }
    fn close(&mut self) -> Result<()> {
        self.0.closes.fetch_add(1, Ordering::SeqCst);
        assert!(
            !self.0.close_panic.load(Ordering::Acquire),
            "injected worker close panic"
        );
        Ok(())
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
            operations: [Operation::Catalog(CatalogOperation::SwitchOpenAll)]
                .into_iter()
                .collect(),
        }
    }
    fn execution_modes(&self) -> BTreeSet<ExecutionMode> {
        [ExecutionMode::WorkerAsync].into_iter().collect()
    }
    fn open_worker(&self, _: &OpenContext<'_>) -> Result<Box<dyn WorkerBackend>> {
        Ok(Box::new(Backend(self.0.clone())))
    }
}
fn fixture(
    block: bool,
) -> (
    tokio::runtime::Runtime,
    WorkerDeviceHandle,
    Arc<Trace>,
    mpsc::Receiver<()>,
    mpsc::Sender<()>,
) {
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
        mode: AtomicUsize::new(0),
        started,
        release: Mutex::new(proceed),
    });
    let registry =
        DriverRegistry::new([Arc::new(Factory(trace.clone())) as Arc<dyn DriverFactory>]).unwrap();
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
    assert!(matches!(
        terminal.actual_request,
        Some(CatalogRequest::SwitchOpenAll)
    ));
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
