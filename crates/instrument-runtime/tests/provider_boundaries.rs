#![cfg(feature = "async")]
use instrument_api::{catalog::*, *};
use instrument_runtime::*;
use std::{
    collections::BTreeSet,
    sync::{
        atomic::{AtomicUsize, Ordering},
        mpsc, Arc, Mutex,
    },
    time::Duration,
};
type Hook = Arc<dyn Fn() -> Result<()> + Send + Sync>;
#[derive(Default)]
struct Trace {
    calls: AtomicUsize,
    closes: AtomicUsize,
    drops: AtomicUsize,
    mode: AtomicUsize,
    call: Mutex<Option<Hook>>,
    close: Mutex<Option<Hook>>,
}
struct Opaque;
impl Drop for Opaque {
    fn drop(&mut self) {
        panic!("opaque payload destructor must never execute");
    }
}
fn opaque_panic() -> ! {
    std::panic::panic_any(Opaque)
}
struct FaultFuture<T> {
    result: Option<Result<T>>,
    mode: usize,
}
impl<T> Unpin for FaultFuture<T> {}
impl<T> std::future::Future for FaultFuture<T> {
    type Output = Result<T>;
    fn poll(
        self: std::pin::Pin<&mut Self>,
        _: &mut std::task::Context<'_>,
    ) -> std::task::Poll<Self::Output> {
        let this = self.get_mut();
        cancellation::verified_admission_untouched();
        if this.mode == 6 {
            opaque_panic();
        }
        if this.mode == 3 || this.mode == 5 {
            return std::task::Poll::Pending;
        }
        std::task::Poll::Ready(this.result.take().unwrap())
    }
}
impl<T> Drop for FaultFuture<T> {
    fn drop(&mut self) {
        if self.mode == 5 {
            cancellation::dispatching();
        } else {
            opaque_panic();
        }
    }
}
struct Backend(Arc<Trace>);
impl Backend {
    fn operations(&self) -> BTreeSet<Operation> {
        if self.0.mode.load(Ordering::Acquire) == 1 {
            opaque_panic();
        }
        [
            Operation::Catalog(CatalogOperation::SwitchOpenAll),
            Operation::Shutdown,
        ]
        .into_iter()
        .collect()
    }
    fn invoke(&mut self) -> Result<CatalogReply> {
        self.0.calls.fetch_add(1, Ordering::SeqCst);
        let hook = self.0.call.lock().unwrap().clone();
        if let Some(hook) = hook {
            hook()?;
        }
        Ok(CatalogReply::Unit)
    }
    fn release(&mut self) -> Result<()> {
        self.0.closes.fetch_add(1, Ordering::SeqCst);
        let hook = self.0.close.lock().unwrap().clone();
        if let Some(hook) = hook {
            hook()?;
        }
        if self.0.mode.load(Ordering::Acquire) == 1 {
            return Err(DriverError::new(ErrorKind::Transport, "release evidence"));
        }
        Ok(())
    }
}
impl LocalCatalogBackend for Backend {
    fn invoke(&mut self, _: CatalogRequest) -> Result<CatalogReply> {
        self.invoke()
    }
}
impl CatalogBackend for Backend {
    fn invoke(&mut self, _: CatalogRequest) -> Result<CatalogReply> {
        self.invoke()
    }
}
impl AsyncCatalogBackend for Backend {
    fn invoke_async(&mut self, _: CatalogRequest) -> DriverFuture<'_, CatalogReply> {
        let mode = self.0.mode.load(Ordering::Acquire);
        if mode >= 3 {
            self.0.calls.fetch_add(1, Ordering::SeqCst);
            return Box::pin(FaultFuture {
                mode,
                result: Some(Err(DriverError::new(
                    ErrorKind::CancelledBeforeDispatch,
                    "original untouched result",
                ))),
            });
        }
        Box::pin(async { self.invoke() })
    }
}
impl LocalSafeShutdown for Backend {
    fn shutdown(&mut self) -> Result<()> {
        opaque_panic()
    }
}
impl AsyncSafeShutdown for Backend {
    fn shutdown(&mut self) -> DriverFuture<'_, ()> {
        Box::pin(async { opaque_panic() })
    }
}
impl DeviceBackend for Backend {
    fn operations(&self) -> BTreeSet<Operation> {
        self.operations()
    }
    fn catalog(&mut self) -> Option<&mut dyn CatalogBackend> {
        Some(self)
    }
    fn close(&mut self) -> Result<()> {
        self.release()
    }
}
impl WorkerBackend for Backend {
    fn operations(&self) -> BTreeSet<Operation> {
        self.operations()
    }
    fn catalog(&mut self) -> Option<&mut dyn LocalCatalogBackend> {
        Some(self)
    }
    fn shutdown(&mut self) -> Option<&mut dyn LocalSafeShutdown> {
        Some(self)
    }
    fn close(&mut self) -> Result<()> {
        self.release()
    }
}
impl Drop for Backend {
    fn drop(&mut self) {
        self.0.drops.fetch_add(1, Ordering::SeqCst);
    }
}
impl AsyncDeviceBackend for Backend {
    fn provides_dispatch_progress(&self) -> bool {
        true
    }
    fn operations(&self) -> BTreeSet<Operation> {
        self.operations()
    }
    fn catalog(&mut self) -> Option<&mut dyn AsyncCatalogBackend> {
        Some(self)
    }
    fn shutdown(&mut self) -> Option<&mut dyn AsyncSafeShutdown> {
        Some(self)
    }
    fn close(&mut self) -> Result<()> {
        self.release()
    }
}
struct Factory(Arc<Trace>);
impl DriverFactory for Factory {
    fn descriptor(&self) -> DriverDescriptor {
        DriverDescriptor {
            id: "test.boundaries".into(),
            contract_major: CONTRACT_MAJOR,
            rules: vec![MatchRule::StandardScpi {
                scheme: "test".into(),
            }],
            operations: [
                Operation::Catalog(CatalogOperation::SwitchOpenAll),
                Operation::Shutdown,
            ]
            .into_iter()
            .collect(),
        }
    }
    fn execution_modes(&self) -> BTreeSet<ExecutionMode> {
        [
            ExecutionMode::Sync,
            ExecutionMode::WorkerAsync,
            ExecutionMode::NativeAsync,
        ]
        .into_iter()
        .collect()
    }
    fn open(&self, _: &OpenContext<'_>) -> Result<Box<dyn DeviceBackend>> {
        Ok(Box::new(Backend(self.0.clone())))
    }
    fn open_worker(&self, _: &OpenContext<'_>) -> Result<Box<dyn WorkerBackend>> {
        Ok(Box::new(Backend(self.0.clone())))
    }
    fn open_native<'a>(
        &'a self,
        _: &'a OpenContext<'_>,
    ) -> DriverFuture<'a, Box<dyn AsyncDeviceBackend>> {
        if self.0.mode.load(Ordering::Acquire) == 2 {
            return Box::pin(FaultFuture {
                result: Some(Ok(
                    Box::new(Backend(self.0.clone())) as Box<dyn AsyncDeviceBackend>
                )),
                mode: 2,
            });
        }
        Box::pin(async { Ok(Box::new(Backend(self.0.clone())) as Box<dyn AsyncDeviceBackend>) })
    }
}
fn setup(trace: &Arc<Trace>) -> (DriverRegistry, Candidate, Selection) {
    (
        DriverRegistry::new([Arc::new(Factory(trace.clone())) as Arc<dyn DriverFactory>]).unwrap(),
        Candidate {
            endpoint: Endpoint {
                scheme: "test".into(),
                address: "test".into(),
            },
            identity: Identity::default(),
        },
        Selection {
            driver_id: Some("test.boundaries".into()),
            ..Default::default()
        },
    )
}
fn runtime() -> tokio::runtime::Runtime {
    tokio::runtime::Builder::new_current_thread()
        .build()
        .unwrap()
}
fn open_worker(rt: &tokio::runtime::Runtime, trace: &Arc<Trace>) -> WorkerDeviceHandle {
    let (r, c, s) = setup(trace);
    rt.block_on(r.open_worker(&c, &s, &BTreeSet::new(), ConnectionOwnership::Owned))
        .unwrap()
}
#[test]
fn validation_panic_retains_actual_release_failure_in_both_async_modes() {
    let rt = runtime();
    for native in [false, true] {
        let trace = Arc::new(Trace::default());
        trace.mode.store(1, Ordering::Release);
        let (r, c, s) = setup(&trace);
        let failure = if native {
            rt.block_on(r.open_native(&c, &s, &BTreeSet::new(), ConnectionOwnership::Owned))
                .err()
                .unwrap()
        } else {
            rt.block_on(r.open_worker(&c, &s, &BTreeSet::new(), ConnectionOwnership::Owned))
                .err()
                .unwrap()
        };
        assert_eq!(failure.kind, ErrorKind::DriverContractViolation);
        assert!(failure.message.contains("capability validation panicked"));
        assert!(failure.message.contains("release evidence"));
        assert_eq!(trace.closes.load(Ordering::SeqCst), 1);
    }
}
#[test]
fn opaque_shutdown_panics_do_not_escape_or_destroy_payload_and_resource_still_closes() {
    let rt = runtime();
    let trace = Arc::new(Trace::default());
    let worker = open_worker(&rt, &trace);
    assert!(worker
        .close_sync(true)
        .unwrap_err()
        .message
        .contains("protocol shutdown panicked"));
    assert!(worker
        .resource_release_snapshot()
        .release_result
        .unwrap()
        .is_ok());
    let trace = Arc::new(Trace::default());
    let (r, c, s) = setup(&trace);
    let native = rt
        .block_on(r.open_native(&c, &s, &BTreeSet::new(), ConnectionOwnership::Owned))
        .unwrap();
    assert!(rt
        .block_on(native.close(true))
        .unwrap_err()
        .message
        .contains("native shutdown future panicked"));
    assert!(native
        .resource_release_snapshot()
        .release_result
        .unwrap()
        .is_ok());
    assert_eq!(trace.closes.load(Ordering::SeqCst), 1);
}
#[test]
fn native_request_close_is_callback_free_and_retains_first_policy() {
    let rt = runtime();
    let trace = Arc::new(Trace::default());
    let (r, c, s) = setup(&trace);
    let native = rt
        .block_on(r.open_native(&c, &s, &BTreeSet::new(), ConnectionOwnership::Owned))
        .unwrap();
    native.request_close(false);
    assert!(native.closing_requested());
    assert_eq!(trace.closes.load(Ordering::SeqCst), 0);
    assert_eq!(
        rt.block_on(native.invoke_async(CatalogRequest::SwitchOpenAll))
            .unwrap_err()
            .kind,
        ErrorKind::SessionClosing
    );
    assert_eq!(
        rt.block_on(native.close(true)).unwrap_err().kind,
        ErrorKind::Shutdown
    );
    assert_eq!(trace.closes.load(Ordering::SeqCst), 1);
    rt.block_on(native.close(false)).unwrap();
}
#[test]
fn transitive_worker_calls_refuse_cycle_without_releasing_healthy_handles() {
    let rt = runtime();
    let ta = Arc::new(Trace::default());
    let tb = Arc::new(Trace::default());
    let a = open_worker(&rt, &ta);
    let b = open_worker(&rt, &tb);
    let aa = a.clone();
    *tb.call.lock().unwrap() = Some(Arc::new(move || {
        assert_eq!(
            aa.close_sync(false).unwrap_err().kind,
            ErrorKind::DriverContractViolation
        );
        Ok(())
    }));
    let bb = b.clone();
    *ta.call.lock().unwrap() = Some(Arc::new(move || {
        bb.invoke(CatalogRequest::SwitchOpenAll)?;
        Ok(())
    }));
    let (done, seen) = mpsc::channel();
    let aa = a.clone();
    let thread = std::thread::spawn(move || {
        done.send(aa.invoke(CatalogRequest::SwitchOpenAll)).unwrap();
    });
    seen.recv_timeout(Duration::from_secs(5))
        .expect("cycle must be refused instead of waiting")
        .unwrap();
    thread.join().unwrap();
    ta.call.lock().unwrap().take();
    tb.call.lock().unwrap().take();
    assert!(!a.recovery_required());
    assert!(!b.recovery_required());
    a.close_sync(false).unwrap();
    b.close_sync(false).unwrap();
}
#[test]
fn joining_independently_started_worker_close_registers_dependency() {
    let rt = runtime();
    let ta = Arc::new(Trace::default());
    let tb = Arc::new(Trace::default());
    let a = open_worker(&rt, &ta);
    let b = open_worker(&rt, &tb);
    let (entered, seen) = mpsc::channel();
    let (continue_close, proceed) = mpsc::channel();
    let proceed = Mutex::new(proceed);
    let refusals = Arc::new(AtomicUsize::new(0));
    let count = refusals.clone();
    let aa = a.clone();
    *tb.close.lock().unwrap() = Some(Arc::new(move || {
        entered.send(()).unwrap();
        proceed
            .lock()
            .unwrap()
            .recv_timeout(Duration::from_secs(5))
            .unwrap();
        if let Err(failure) = aa.close_sync(false) {
            assert_eq!(failure.kind, ErrorKind::DriverContractViolation);
            count.fetch_add(1, Ordering::SeqCst);
        }
        Ok(())
    }));
    b.request_close(false);
    seen.recv_timeout(Duration::from_secs(5)).unwrap();
    let bb = b.clone();
    let count = refusals.clone();
    *ta.call.lock().unwrap() = Some(Arc::new(move || {
        continue_close.send(()).unwrap();
        let result = bb.close_sync(false);
        if let Err(failure) = &result {
            assert_eq!(failure.kind, ErrorKind::DriverContractViolation);
            count.fetch_add(1, Ordering::SeqCst);
        }
        result
    }));
    // B's callback may run just before A registers its wait: B then waits for A;
    // A must detect the resulting cycle when it tries to join B.
    let (done, seen) = mpsc::channel();
    let aa = a.clone();
    let thread = std::thread::spawn(move || {
        done.send(aa.invoke(CatalogRequest::SwitchOpenAll)).unwrap();
    });
    let result = seen
        .recv_timeout(Duration::from_secs(5))
        .expect("independent close cycle must not deadlock");
    // Either ingress may be the one to refuse, so source invocation can fail.
    if let Err(failure) = result {
        assert_eq!(failure.kind, ErrorKind::DriverContractViolation);
    }
    thread.join().unwrap();
    assert!(refusals.load(Ordering::SeqCst) >= 1);
    ta.call.lock().unwrap().take();
    tb.close.lock().unwrap().take();
    a.close_sync(false).unwrap();
    b.close_sync(false).unwrap();
}

#[test]
fn acquired_native_backend_is_explicitly_released_when_factory_future_destruction_fails() {
    let rt = runtime();
    let trace = Arc::new(Trace::default());
    trace.mode.store(2, Ordering::Release);
    let (r, c, s) = setup(&trace);
    let failure = rt
        .block_on(r.open_native(&c, &s, &BTreeSet::new(), ConnectionOwnership::Owned))
        .err()
        .unwrap();
    assert_eq!(failure.kind, ErrorKind::DriverContractViolation);
    assert!(failure.message.contains("future destruction panicked"));
    assert_eq!(trace.closes.load(Ordering::SeqCst), 1);
    assert_eq!(trace.drops.load(Ordering::SeqCst), 1);
}
#[test]
fn native_future_destruction_failure_or_mutation_revokes_untouched_proof() {
    use std::future::Future;
    for mode in [3, 4, 5, 6] {
        let rt = runtime();
        let trace = Arc::new(Trace::default());
        let (r, c, s) = setup(&trace);
        let native = rt
            .block_on(r.open_native(&c, &s, &BTreeSet::new(), ConnectionOwnership::Owned))
            .unwrap();
        trace.mode.store(mode, Ordering::Release);
        if mode == 3 || mode == 5 {
            let waker = std::task::Waker::noop();
            let mut pending = Box::pin(native.invoke_async(CatalogRequest::SwitchOpenAll));
            assert!(pending
                .as_mut()
                .poll(&mut std::task::Context::from_waker(waker))
                .is_pending());
            drop(pending);
        } else {
            let failure = rt
                .block_on(native.invoke_async(CatalogRequest::SwitchOpenAll))
                .unwrap_err();
            assert_eq!(failure.kind, ErrorKind::DriverContractViolation);
            if mode == 4 {
                assert!(failure.message.contains("original untouched result"));
            }
            assert!(failure.message.contains("future destruction panicked"));
        }
        assert!(
            native.recovery_required(),
            "mode{mode} must retain quarantine"
        );
        assert_eq!(
            rt.block_on(native.invoke_async(CatalogRequest::SwitchOpenAll))
                .unwrap_err()
                .kind,
            ErrorKind::SessionNeedsRecovery
        );
        assert_eq!(trace.calls.load(Ordering::SeqCst), 1);
        rt.block_on(native.close(false)).unwrap();
        assert_eq!(trace.closes.load(Ordering::SeqCst), 1);
    }
}
