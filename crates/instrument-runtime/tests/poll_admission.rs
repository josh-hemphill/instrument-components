use instrument_api::{cancellation::CancellationFlag, catalog::*, *};
use instrument_runtime::*;
use std::{
    collections::BTreeSet,
    sync::{
        atomic::{AtomicBool, AtomicUsize, Ordering},
        Arc,
    },
    time::Duration,
};

const POLL: Operation = Operation::Catalog(CatalogOperation::OscilloscopePollSingle);
const ABORT: Operation = Operation::Catalog(CatalogOperation::OscilloscopeAbortAcquisition);
const WINDOW: Duration = Duration::from_millis(1);

struct Clock(Duration, Option<CancellationFlag>);
impl InvocationClock for Clock {
    fn now(&self) -> Result<Duration> {
        if let Some(stop) = &self.1 {
            stop.cancel();
        }
        Ok(self.0)
    }
}
fn ticket(now: Duration, stop: Option<CancellationFlag>) -> InvocationDeadline {
    InvocationDeadline::new(
        Arc::new(Clock(now, stop)),
        Duration::ZERO,
        WINDOW,
        Duration::ZERO,
    )
    .unwrap()
}

#[derive(Default)]
struct Trace {
    calls: AtomicUsize,
    removed: AtomicBool,
    decline: AtomicBool,
    ready: bool,
    on_reply: Option<Box<dyn Fn() + Send + Sync>>,
}
#[derive(Clone)]
struct Provider(Arc<Trace>);
impl CatalogBackend for Provider {
    fn invoke(&mut self, request: CatalogRequest) -> Result<CatalogReply> {
        let reply = match request {
            CatalogRequest::OscilloscopePollSingle => CatalogReply::Boolean(self.0.ready),
            CatalogRequest::OscilloscopeAbortAcquisition => CatalogReply::Unit,
            _ => panic!("unexpected scope request {request:?}"),
        };
        self.0.calls.fetch_add(1, Ordering::SeqCst);
        if let Some(hook) = &self.0.on_reply {
            hook();
        }
        if self.0.decline.load(Ordering::SeqCst) {
            return Err(DriverError::new(
                ErrorKind::CancelledBeforeDispatch,
                "provider declined",
            ));
        }
        Ok(reply)
    }
}
impl DeviceBackend for Provider {
    fn operations(&self) -> BTreeSet<Operation> {
        [POLL, ABORT].into()
    }
    fn catalog(&mut self) -> Option<&mut dyn CatalogBackend> {
        (!self.0.removed.load(Ordering::SeqCst)).then_some(self)
    }
    fn close(&mut self) -> Result<()> {
        Ok(())
    }
}
#[cfg(feature = "async")]
impl AsyncCatalogBackend for Provider {
    fn invoke_async(&mut self, request: CatalogRequest) -> DriverFuture<'_, CatalogReply> {
        Box::pin(async move {
            tokio::task::yield_now().await;
            self.invoke(request)
        })
    }
}
#[cfg(feature = "async")]
impl AsyncDeviceBackend for Provider {
    fn operations(&self) -> BTreeSet<Operation> {
        [POLL, ABORT].into()
    }
    fn catalog(&mut self) -> Option<&mut dyn AsyncCatalogBackend> {
        (!self.0.removed.load(Ordering::SeqCst)).then_some(self)
    }
    fn close(&mut self) -> Result<()> {
        Ok(())
    }
}
impl DriverFactory for Provider {
    fn descriptor(&self) -> DriverDescriptor {
        DriverDescriptor {
            id: "test.poll".into(),
            contract_major: CONTRACT_MAJOR,
            rules: vec![MatchRule::StandardScpi {
                scheme: "test".into(),
            }],
            operations: [POLL, ABORT].into(),
        }
    }
    fn execution_modes(&self) -> BTreeSet<ExecutionMode> {
        [ExecutionMode::Sync, ExecutionMode::NativeAsync].into()
    }
    fn open(&self, _: &OpenContext<'_>) -> Result<Box<dyn DeviceBackend>> {
        Ok(Box::new(self.clone()))
    }
    #[cfg(feature = "async")]
    fn open_native<'a>(
        &'a self,
        _: &'a OpenContext<'_>,
    ) -> DriverFuture<'a, Box<dyn AsyncDeviceBackend>> {
        Box::pin(async { Ok(Box::new(self.clone()) as Box<dyn AsyncDeviceBackend>) })
    }
}

fn registry(trace: &Arc<Trace>) -> DriverRegistry {
    DriverRegistry::new([Arc::new(Provider(trace.clone())) as Arc<dyn DriverFactory>]).unwrap()
}
fn candidate() -> Candidate {
    Candidate {
        endpoint: Endpoint {
            scheme: "test".into(),
            address: "poll".into(),
        },
        identity: Identity::default(),
    }
}
fn sync(trace: &Arc<Trace>) -> DeviceHandle {
    registry(trace)
        .open(
            &candidate(),
            &Selection {
                driver_id: Some("test.poll".into()),
                ..Default::default()
            },
            &BTreeSet::new(),
            ExecutionMode::Sync,
            ConnectionOwnership::Owned,
        )
        .unwrap()
}
fn exercise_admission(
    trace: &Trace,
    poll: impl Fn(InvocationDeadline) -> Result<Option<CatalogReply>>,
) {
    {
        let stop = CancellationFlag::default();
        stop.cancel();
        let _scope = stop.enter();
        assert_eq!(
            poll(ticket(WINDOW, None)).unwrap_err().kind,
            ErrorKind::CancelledBeforeDispatch
        );
    }
    assert!(poll(ticket(WINDOW, None)).unwrap().is_none());
    for now in [Duration::ZERO, WINDOW] {
        let stop = CancellationFlag::default();
        let _scope = stop.enter();
        let result = poll(ticket(now, Some(stop.clone())));
        assert!(stop.is_cancelled());
        if now == WINDOW {
            assert!(result.unwrap().is_none());
        } else {
            assert_eq!(result.unwrap_err().kind, ErrorKind::CancelledBeforeDispatch);
        }
    }
    assert_eq!(trace.calls.load(Ordering::SeqCst), 0);
    // A fresh ticket succeeds without recovery after every refusal.
    assert!(matches!(
        poll(ticket(Duration::ZERO, None)),
        Ok(Some(CatalogReply::Boolean(false)))
    ));
    trace.removed.store(true, Ordering::SeqCst);
    assert_eq!(
        poll(ticket(WINDOW, None)).unwrap_err().kind,
        ErrorKind::DriverContractViolation
    );
    assert_eq!(
        poll(ticket(Duration::ZERO, None)).unwrap_err().kind,
        ErrorKind::SessionNeedsRecovery
    );
    assert_eq!(trace.calls.load(Ordering::SeqCst), 1);
}

fn check_scope_boundary(trace: &Trace, invoke: impl Fn(CatalogRequest) -> Result<ScopeDispatch>) {
    assert_eq!(
        invoke(CatalogRequest::OscilloscopeWaitSingle)
            .unwrap_err()
            .kind,
        ErrorKind::InvalidArgument
    );
    assert_eq!(trace.calls.load(Ordering::SeqCst), 0);
    trace.decline.store(true, Ordering::SeqCst);
    assert_eq!(
        invoke(CatalogRequest::OscilloscopePollSingle)
            .unwrap_err()
            .kind,
        ErrorKind::CancelledBeforeDispatch
    );
    assert_eq!(trace.calls.load(Ordering::SeqCst), 1);
}

#[test]
fn scope_admission_rejects_legacy_requests_and_preserves_provider_cancellation() {
    let trace = Arc::new(Trace::default());
    let handle = sync(&trace);
    check_scope_boundary(&trace, |request| {
        handle.try_scope_before(request, ticket(Duration::ZERO, None))
    });
    #[cfg(feature = "async")]
    {
        let rt = tokio::runtime::Builder::new_current_thread()
            .build()
            .unwrap();
        let trace = Arc::new(Trace::default());
        let handle = native(&rt, &trace);
        check_scope_boundary(&trace, |request| {
            rt.block_on(handle.try_scope_before(request, ticket(Duration::ZERO, None)))
        });
        assert!(!handle.recovery_required());
        rt.block_on(handle.close(false)).unwrap();
    }
}

#[test]
fn sync_poll_preserves_admission_evidence() {
    let trace = Arc::new(Trace::default());
    let handle = sync(&trace);
    exercise_admission(&trace, |ticket| handle.try_poll_single_before(ticket));
}

#[test]
fn sync_poll_cancelled_while_waiting_never_dispatches() {
    use std::{
        sync::{mpsc, Mutex},
        thread,
    };
    const BOUND: Duration = Duration::from_secs(5);
    let (entered, first_started) = mpsc::channel();
    let (release, wait) = mpsc::channel();
    let wait = Mutex::new(wait);
    let trace = Arc::new(Trace {
        on_reply: Some(Box::new(move || {
            entered.send(()).unwrap();
            wait.lock().unwrap().recv_timeout(BOUND).unwrap();
        })),
        ..Default::default()
    });
    let handle = sync(&trace);
    thread::scope(|threads| {
        let first = threads.spawn(|| handle.try_poll_single_before(ticket(Duration::ZERO, None)));
        first_started.recv_timeout(BOUND).unwrap();
        let stop = CancellationFlag::default();
        let token = stop.clone();
        let queued_handle = handle.clone();
        let queued = threads.spawn(move || {
            let _scope = token.enter();
            queued_handle.try_poll_single_before(ticket(WINDOW, None))
        });
        let start = std::time::Instant::now();
        while handle.pending_operations() == 0 {
            assert!(start.elapsed() < BOUND);
            thread::yield_now();
        }
        stop.cancel();
        assert_eq!(
            queued.join().unwrap().unwrap_err().kind,
            ErrorKind::CancelledBeforeDispatch
        );
        release.send(()).unwrap();
        assert!(first.join().unwrap().unwrap().is_some());
    });
    assert_eq!(trace.calls.load(Ordering::SeqCst), 1);
    assert!(handle
        .try_poll_single_before(ticket(WINDOW, None))
        .unwrap()
        .is_none());
}

#[test]
fn sync_poll_cancelled_on_return_requires_recovery() {
    let stop = CancellationFlag::default();
    let token = stop.clone();
    let trace = Arc::new(Trace {
        on_reply: Some(Box::new(move || token.cancel())),
        ..Default::default()
    });
    let handle = sync(&trace);
    let poll = || handle.try_poll_single_before(ticket(Duration::ZERO, None));
    {
        let _scope = stop.enter();
        assert_eq!(poll().unwrap_err().kind, ErrorKind::Cancelled);
    }
    assert_eq!(poll().unwrap_err().kind, ErrorKind::SessionNeedsRecovery);
    assert_eq!(trace.calls.load(Ordering::SeqCst), 1);
}

#[cfg(feature = "async")]
fn native(rt: &tokio::runtime::Runtime, trace: &Arc<Trace>) -> NativeDeviceHandle {
    rt.block_on(registry(trace).open_native(
        &candidate(),
        &Selection {
            driver_id: Some("test.poll".into()),
            ..Default::default()
        },
        &BTreeSet::new(),
        ConnectionOwnership::Owned,
    ))
    .unwrap()
}

#[cfg(feature = "async")]
#[test]
fn native_poll_preserves_admission_evidence() {
    let rt = tokio::runtime::Builder::new_current_thread()
        .build()
        .unwrap();
    let trace = Arc::new(Trace::default());
    let handle = native(&rt, &trace);
    exercise_admission(&trace, |ticket| {
        rt.block_on(handle.try_poll_single_before(ticket))
    });
    assert!(handle.recovery_required());
    rt.block_on(handle.close(false)).unwrap();
}

#[cfg(feature = "async")]
#[test]
fn native_poll_cancelled_while_waiting_never_dispatches() {
    use std::{
        future::Future,
        pin::pin,
        task::{Context, Waker},
    };
    let rt = tokio::runtime::Builder::new_current_thread()
        .build()
        .unwrap();
    let trace = Arc::new(Trace::default());
    let handle = native(&rt, &trace);
    let mut first = pin!(handle.try_poll_single_before(ticket(Duration::ZERO, None)));
    let mut queued = pin!(handle.try_poll_single_before(ticket(WINDOW, None)));
    let mut context = Context::from_waker(Waker::noop());
    let _runtime = rt.enter();
    assert!(first.as_mut().poll(&mut context).is_pending());
    let stop = CancellationFlag::default();
    {
        let _scope = stop.enter();
        assert!(queued.as_mut().poll(&mut context).is_pending());
    }
    assert_eq!(handle.pending_operations(), 1);
    stop.cancel();
    assert!(rt.block_on(first).unwrap().is_some());
    {
        let _scope = stop.enter();
        assert_eq!(
            rt.block_on(queued).unwrap_err().kind,
            ErrorKind::CancelledBeforeDispatch
        );
    }
    assert!(!handle.recovery_required());
    assert_eq!(trace.calls.load(Ordering::SeqCst), 1);
    rt.block_on(handle.close(false)).unwrap();
}

#[cfg(feature = "async")]
fn native_cancel_on_reply(ready: bool, abort: bool) {
    let rt = tokio::runtime::Builder::new_current_thread()
        .build()
        .unwrap();
    let stop = CancellationFlag::default();
    let token = stop.clone();
    let trace = Arc::new(Trace {
        ready,
        on_reply: Some(Box::new(move || token.cancel())),
        ..Default::default()
    });
    let handle = native(&rt, &trace);
    let poll = || rt.block_on(handle.try_poll_single_before(ticket(Duration::ZERO, None)));
    {
        let _scope = stop.enter();
        let failure = if abort {
            rt.block_on(handle.try_scope_before(
                CatalogRequest::OscilloscopeAbortAcquisition,
                ticket(Duration::ZERO, None),
            ))
            .unwrap_err()
        } else {
            poll().unwrap_err()
        };
        assert_eq!(failure.kind, ErrorKind::Cancelled);
    }
    assert!(handle.recovery_required());
    assert_eq!(poll().unwrap_err().kind, ErrorKind::SessionNeedsRecovery);
    assert_eq!(trace.calls.load(Ordering::SeqCst), 1);
    rt.block_on(handle.close(false)).unwrap();
}

#[cfg(feature = "async")]
#[test]
fn native_pending_poll_cancelled_on_return_requires_recovery() {
    native_cancel_on_reply(false, false);
}

#[cfg(feature = "async")]
#[test]
fn native_ready_poll_cancelled_on_return_requires_recovery() {
    native_cancel_on_reply(true, false);
}

#[cfg(feature = "async")]
#[test]
fn native_abort_cancelled_on_return_requires_recovery() {
    native_cancel_on_reply(false, true);
}
