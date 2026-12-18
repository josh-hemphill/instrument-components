use instrument_api::{cancellation::CancellationFlag, catalog::*, *};
use instrument_scpi::{
    procedural::{Device, Engine, Step},
    *,
};
use std::{
    collections::BTreeSet,
    sync::{Arc, Condvar, Mutex},
    time::{Duration, Instant},
};
#[derive(Default)]
struct Gate {
    state: Mutex<(bool, bool, Option<std::task::Waker>)>,
    changed: Condvar,
}
impl Gate {
    fn wait(&self) {
        let mut s = self.state.lock().unwrap();
        s.0 = true;
        self.changed.notify_all();
        // A notification or spurious wakeup does not prove release. Keep
        // the original five-second bound across all predicate checks.
        let (state, _) = self
            .changed
            .wait_timeout_while(s, Duration::from_secs(5), |state| !state.1)
            .unwrap();
        assert!(state.1, "bounded test transfer timed out");
    }
    fn entered(&self) {
        let mut s = self.state.lock().unwrap();
        let start = Instant::now();
        while !s.0 {
            assert!(start.elapsed() < Duration::from_secs(5));
            s = self
                .changed
                .wait_timeout(s, Duration::from_millis(10))
                .unwrap()
                .0;
        }
    }
    fn release(&self) {
        let mut s = self.state.lock().unwrap();
        s.1 = true;
        if let Some(w) = s.2.take() {
            w.wake();
        }
        self.changed.notify_all();
    }
    #[cfg(feature = "async")]
    async fn wait_async(&self) {
        std::future::poll_fn(|cx| {
            let mut s = self.state.lock().unwrap();
            s.0 = true;
            self.changed.notify_all();
            if s.1 {
                std::task::Poll::Ready(())
            } else {
                s.2 = Some(cx.waker().clone());
                std::task::Poll::Pending
            }
        })
        .await;
    }
}
#[derive(Clone)]
struct Host {
    gate: Arc<Gate>,
    events: Arc<Mutex<Vec<String>>>,
    hold_query: bool,
    malformed: bool,
}
impl Host {
    fn record(&self, m: &str) {
        self.events.lock().unwrap().push(m.into());
    }
}
impl MessageIo for Host {
    fn capabilities(&self) -> MessageCapabilities {
        MessageCapabilities {
            max_body_bytes: 256,
            raw_messages: true,
            end_of_message: true,
            ..Default::default()
        }
    }
    fn write(&mut self, m: &str) -> Result<()> {
        self.record(m);
        Ok(())
    }
    fn query(&mut self, m: &str) -> Result<String> {
        self.record(m);
        if self.hold_query {
            self.gate.wait();
        }
        Ok("1".into())
    }
    fn query_bytes(&mut self, m: &str, _: usize) -> Result<Vec<u8>> {
        self.record(m);
        self.gate.wait();
        Ok(vec![if self.malformed { 255 } else { 1 }])
    }
    fn close(&mut self) -> Result<()> {
        Ok(())
    }
}
#[cfg(feature = "async")]
impl AsyncMessageIo for Host {
    fn capabilities(&self) -> MessageCapabilities {
        MessageIo::capabilities(self)
    }
    fn write<'a>(&'a mut self, m: &'a str) -> DriverFuture<'a, ()> {
        Box::pin(async move {
            self.record(m);
            Ok(())
        })
    }
    fn query<'a>(&'a mut self, m: &'a str) -> DriverFuture<'a, String> {
        Box::pin(async move {
            self.record(m);
            if self.hold_query {
                self.gate.wait_async().await;
            }
            Ok("1".into())
        })
    }
    fn query_bytes<'a>(&'a mut self, m: &'a str, _: usize) -> DriverFuture<'a, Vec<u8>> {
        Box::pin(async move {
            self.record(m);
            self.gate.wait_async().await;
            Ok(vec![if self.malformed { 255 } else { 1 }])
        })
    }
    fn close(&mut self) -> Result<()> {
        Ok(())
    }
}
#[derive(Clone, Copy)]
enum Plan {
    Guard,
    Raw,
    Commit,
    Settle,
    SlowGuard,
    Predicate,
    Mutation,
    LateEoi,
}
struct Subject {
    plan: Plan,
    budget: Option<Duration>,
    invalidated: Arc<Mutex<bool>>,
    callback: Arc<Gate>,
}
impl Engine for Subject {
    type Check = ();
    fn operations(&self) -> BTreeSet<Operation> {
        [Operation::Catalog(CatalogOperation::SwitchOpenAll)].into()
    }
    fn operation_budget(&self, _: &CatalogRequest) -> Result<Option<Duration>> {
        Ok(self.budget)
    }
    fn prepare(&self, _: &CatalogRequest) -> Result<Vec<Step<()>>> {
        Ok(match self.plan {
            Plan::Predicate => vec![Step::When {
                condition: (),
                step: Box::new(Step::Write("forbidden".into())),
            }],
            Plan::Mutation => vec![Step::Write("forbidden".into())],
            Plan::LateEoi => vec![
                Step::Text {
                    message: "data?".into(),
                    check: (),
                    max_bytes: 8,
                    multiline: false,
                    end_of_message: true,
                },
                Step::Write("forbidden".into()),
            ],
            Plan::Guard | Plan::SlowGuard => vec![
                Step::Query("guard?".into(), ()),
                Step::Write("forbidden".into()),
            ],
            Plan::Raw => vec![
                Step::Raw {
                    message: "data?".into(),
                    check: (),
                    max_bytes: 8,
                },
                Step::Write("forbidden".into()),
            ],
            Plan::Commit => vec![Step::Write("act".into())],
            Plan::Settle => vec![
                Step::Settle(Duration::from_secs(60)),
                Step::Write("forbidden".into()),
            ],
        })
    }
    fn should_run(&self, _: &()) -> Result<bool> {
        if matches!(self.plan, Plan::Predicate) {
            self.callback.wait();
        }
        Ok(true)
    }
    fn first_mutation(&mut self, _: &CatalogRequest) {
        if matches!(self.plan, Plan::Mutation) {
            self.callback.wait();
        }
    }
    fn decode(&self, _: (), _: &str) -> Result<Option<CatalogReply>> {
        if matches!(self.plan, Plan::SlowGuard) {
            self.callback.wait();
        }
        Err(DriverError::new(
            ErrorKind::InvalidArgument,
            "known guard refusal",
        ))
    }
    fn decode_bytes(&self, _: (), _: &[u8]) -> Result<Option<CatalogReply>> {
        Ok(None)
    }
    fn commit(&mut self, _: &CatalogRequest) {
        if matches!(self.plan, Plan::Commit) {
            std::thread::sleep(Duration::from_millis(30));
        }
    }
    fn invalidate(&mut self) {
        *self.invalidated.lock().unwrap() = true;
    }
}
fn fixture(plan: Plan, budget: Option<Duration>) -> (Subject, Host) {
    let gate = Arc::new(Gate::default());
    (
        Subject {
            plan,
            budget,
            invalidated: Arc::default(),
            callback: gate.clone(),
        },
        Host {
            gate,
            events: Arc::default(),
            hold_query: !matches!(plan, Plan::SlowGuard),
            malformed: matches!(plan, Plan::LateEoi),
        },
    )
}
#[test]
fn cancelled_complete_guard_cannot_hide_cancellation_or_dispatch_followup() {
    let (engine, host) = fixture(Plan::Guard, None);
    let flag = CancellationFlag::default();
    let thread = std::thread::spawn({
        let (host, flag) = (host.clone(), flag.clone());
        move || {
            let _scope = flag.enter();
            let mut d = Device::new(engine, Box::new(host), ConnectionOwnership::Borrowed);
            let e = d.invoke(CatalogRequest::SwitchOpenAll).unwrap_err();
            assert_eq!(
                d.invoke(CatalogRequest::SwitchOpenAll).unwrap_err().kind,
                ErrorKind::SessionNeedsRecovery
            );
            e
        }
    });
    host.gate.entered();
    flag.cancel();
    assert!(!thread.is_finished());
    host.gate.release();
    assert_eq!(thread.join().unwrap().kind, ErrorKind::Cancelled);
    assert_eq!(*host.events.lock().unwrap(), ["guard?"]);
    // Scope is invocation-local and does not contaminate a later operation on this thread.
    instrument_api::cancellation::check(false).unwrap();
}
#[test]
fn deadline_includes_commit_and_interrupts_settle_without_wire_followup() {
    for plan in [Plan::Commit, Plan::Settle] {
        let (engine, host) = fixture(plan, Some(Duration::from_millis(5)));
        let invalidated = engine.invalidated.clone();
        let mut d = Device::new(
            engine,
            Box::new(host.clone()),
            ConnectionOwnership::Borrowed,
        );
        let start = Instant::now();
        assert_eq!(
            d.invoke(CatalogRequest::SwitchOpenAll).unwrap_err().kind,
            ErrorKind::Timeout
        );
        assert!(start.elapsed() < Duration::from_secs(1));
        assert!(!host.events.lock().unwrap().iter().any(|m| m == "forbidden"));
        if matches!(plan, Plan::Commit) {
            assert!(*invalidated.lock().unwrap());
        }
    }
}
#[cfg(feature = "async")]
#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn native_raw_drain_overrides_short_operation_budget_without_early_success() {
    use instrument_scpi::procedural::AsyncDevice;
    let (engine, host) = fixture(Plan::Raw, Some(Duration::from_millis(10)));
    let task = tokio::spawn({
        let host = host.clone();
        async move {
            let mut d = AsyncDevice::new(engine, Box::new(host), ConnectionOwnership::Borrowed);
            let e = d
                .invoke_async(CatalogRequest::SwitchOpenAll)
                .await
                .unwrap_err();
            assert_eq!(
                d.invoke_async(CatalogRequest::SwitchOpenAll)
                    .await
                    .unwrap_err()
                    .kind,
                ErrorKind::SessionNeedsRecovery
            );
            e
        }
    });
    host.gate.entered();
    tokio::time::sleep(Duration::from_millis(30)).await;
    assert!(
        !task.is_finished(),
        "in-flight native message released early"
    );
    host.gate.release();
    assert_eq!(task.await.unwrap().kind, ErrorKind::Timeout);
    assert_eq!(*host.events.lock().unwrap(), ["data?"]);
}

#[cfg(feature = "async")]
mod admission {
    use super::*;
    use instrument_runtime::*;
    use instrument_scpi::coordination::*;
    impl Connector for Host {
        fn open(&self, _: &OpenContext<'_>) -> Result<Box<dyn MessageIo>> {
            Ok(Box::new(self.clone()))
        }
    }
    impl AsyncConnector for Host {
        fn open<'a>(&'a self, _: &'a OpenContext<'_>) -> DriverFuture<'a, Box<dyn AsyncMessageIo>> {
            Box::pin(async move { Ok(Box::new(self.clone()) as Box<dyn AsyncMessageIo>) })
        }
    }
    struct Factory {
        sync: Arc<dyn Connector>,
        native: Arc<dyn AsyncConnector>,
    }
    fn subject() -> Subject {
        Subject {
            plan: Plan::Guard,
            budget: None,
            invalidated: Arc::default(),
            callback: Arc::default(),
        }
    }
    impl DriverFactory for Factory {
        fn descriptor(&self) -> DriverDescriptor {
            DriverDescriptor {
                id: "test.control".into(),
                contract_major: CONTRACT_MAJOR,
                rules: vec![MatchRule::ExactIdentity {
                    scheme: "scpi".into(),
                    manufacturer: "Example".into(),
                    model: "Control".into(),
                }],
                operations: subject().operations(),
            }
        }
        fn execution_modes(&self) -> BTreeSet<ExecutionMode> {
            [
                ExecutionMode::Sync,
                ExecutionMode::WorkerAsync,
                ExecutionMode::NativeAsync,
            ]
            .into()
        }
        fn open(&self, c: &OpenContext<'_>) -> Result<Box<dyn DeviceBackend>> {
            Ok(Box::new(Device::new(
                subject(),
                self.sync.open(c)?,
                c.ownership,
            )))
        }
        fn open_native<'a>(
            &'a self,
            c: &'a OpenContext<'_>,
        ) -> DriverFuture<'a, Box<dyn AsyncDeviceBackend>> {
            Box::pin(async move {
                Ok(Box::new(instrument_scpi::procedural::AsyncDevice::new(
                    subject(),
                    self.native.open(c).await?,
                    c.ownership,
                )) as Box<dyn AsyncDeviceBackend>)
            })
        }
    }
    fn key() -> BusKey {
        BusKey {
            provider: "control-provider".into(),
            board: 0,
        }
    }
    fn candidate(name: &str) -> Candidate {
        Candidate {
            endpoint: Endpoint {
                scheme: "scpi".into(),
                address: name.into(),
            },
            identity: Identity::default(),
        }
    }
    fn fixture() -> (DriverRegistry, BusCoordinator, Host) {
        let (_, host) = super::fixture(Plan::Guard, None);
        let board = BusCoordinator::default();
        board.register_bus(key(), None).unwrap();
        let bindings = [("alpha", 1), ("beta", 2)]
            .map(|(name, primary)| BusBinding {
                endpoint: candidate(name).endpoint,
                bus: key(),
                device: DeviceAddress {
                    primary,
                    secondary: None,
                },
            })
            .to_vec();
        let factory = Factory {
            sync: Arc::new(
                CoordinatedConnector::new(Arc::new(host.clone()), board.clone(), bindings.clone())
                    .unwrap(),
            ),
            native: Arc::new(
                CoordinatedAsyncConnector::new(Arc::new(host.clone()), board.clone(), bindings)
                    .unwrap(),
            ),
        };
        (
            DriverRegistry::new(vec![Arc::new(factory) as Arc<dyn DriverFactory>]).unwrap(),
            board,
            host,
        )
    }
    async fn queued(board: &BusCoordinator) {
        tokio::time::timeout(Duration::from_secs(5), async {
            while board.snapshot(&key()).unwrap().pending != 1 {
                tokio::task::yield_now().await;
            }
        })
        .await
        .unwrap();
    }
    #[tokio::test(flavor = "multi_thread", worker_threads = 2)]
    async fn dropped_native_queued_behind_board_does_not_poison_untouched_handle() {
        let (registry, board, host) = fixture();
        let select = Selection {
            driver_id: Some("test.control".into()),
            ..Default::default()
        };
        let a = registry
            .open_native(
                &candidate("alpha"),
                &select,
                &BTreeSet::new(),
                ConnectionOwnership::Owned,
            )
            .await
            .unwrap();
        let b = registry
            .open_native(
                &candidate("beta"),
                &select,
                &BTreeSet::new(),
                ConnectionOwnership::Owned,
            )
            .await
            .unwrap();
        let first = tokio::spawn({
            let a = a.clone();
            async move { a.invoke_async(CatalogRequest::SwitchOpenAll).await }
        });
        host.gate.entered();
        let queued_call = tokio::spawn({
            let b = b.clone();
            async move { b.invoke_async(CatalogRequest::SwitchOpenAll).await }
        });
        queued(&board).await;
        queued_call.abort();
        assert!(queued_call.await.unwrap_err().is_cancelled());
        assert!(!b.recovery_required());
        assert_eq!(host.events.lock().unwrap().len(), 1);
        assert!(board.snapshot(&key()).unwrap().active);
        host.gate.release();
        assert_eq!(
            first.await.unwrap().unwrap_err().kind,
            ErrorKind::InvalidArgument
        );
        assert_eq!(
            b.invoke_async(CatalogRequest::SwitchOpenAll)
                .await
                .unwrap_err()
                .kind,
            ErrorKind::InvalidArgument
        );
        assert!(!b.recovery_required());
        a.close(false).await.unwrap();
        b.close(false).await.unwrap();
    }
    #[tokio::test(flavor = "multi_thread", worker_threads = 2)]
    async fn abandoned_worker_waiting_on_board_skips_io_and_recovery() {
        let (registry, board, host) = fixture();
        let select = Selection {
            driver_id: Some("test.control".into()),
            ..Default::default()
        };
        let a = registry
            .open(
                &candidate("alpha"),
                &select,
                &BTreeSet::new(),
                ExecutionMode::Sync,
                ConnectionOwnership::Owned,
            )
            .unwrap();
        let b = registry
            .open_worker(
                &candidate("beta"),
                &select,
                &BTreeSet::new(),
                ConnectionOwnership::Owned,
            )
            .await
            .unwrap();
        let first = std::thread::spawn(move || {
            let result = a.invoke(CatalogRequest::SwitchOpenAll);
            a.close(false).unwrap();
            result
        });
        host.gate.entered();
        let queued_call = tokio::spawn({
            let b = b.clone();
            async move { b.invoke_async(CatalogRequest::SwitchOpenAll).await }
        });
        queued(&board).await;
        queued_call.abort();
        assert!(queued_call.await.unwrap_err().is_cancelled());
        tokio::time::timeout(Duration::from_secs(5), async {
            while board.snapshot(&key()).unwrap().pending != 0 || b.draining() {
                tokio::task::yield_now().await;
            }
        })
        .await
        .unwrap();
        assert!(!b.recovery_required());
        assert_eq!(host.events.lock().unwrap().len(), 1);
        host.gate.release();
        assert_eq!(
            first.join().unwrap().unwrap_err().kind,
            ErrorKind::InvalidArgument
        );
        assert_eq!(
            b.invoke_async(CatalogRequest::SwitchOpenAll)
                .await
                .unwrap_err()
                .kind,
            ErrorKind::InvalidArgument
        );
        assert!(!b.recovery_required());
        b.close(false).await.unwrap();
    }
}

#[test]
fn cancellation_during_decoder_cannot_become_healthy_refusal() {
    let (engine, host) = fixture(Plan::SlowGuard, None);
    let flag = CancellationFlag::default();
    let task = std::thread::spawn({
        let (host, flag) = (host.clone(), flag.clone());
        move || {
            let _scope = flag.enter();
            let mut device = Device::new(engine, Box::new(host), ConnectionOwnership::Borrowed);
            let e = device.invoke(CatalogRequest::SwitchOpenAll).unwrap_err();
            assert_eq!(
                device
                    .invoke(CatalogRequest::SwitchOpenAll)
                    .unwrap_err()
                    .kind,
                ErrorKind::SessionNeedsRecovery
            );
            e
        }
    });
    host.gate.entered();
    flag.cancel();
    assert!(!task.is_finished());
    host.gate.release();
    assert_eq!(task.join().unwrap().kind, ErrorKind::Cancelled);
    assert_eq!(*host.events.lock().unwrap(), ["guard?"]);
}
#[cfg(feature = "async")]
#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn callback_and_malformed_eoi_boundaries_respect_deadline_before_outcome_or_io() {
    use instrument_scpi::procedural::AsyncDevice;
    for native in [false, true] {
        for plan in [
            Plan::SlowGuard,
            Plan::Predicate,
            Plan::Mutation,
            Plan::LateEoi,
        ] {
            let (engine, host) = fixture(plan, Some(Duration::from_millis(10)));
            let task = tokio::spawn({
                let host = host.clone();
                async move {
                    if native {
                        let mut device =
                            AsyncDevice::new(engine, Box::new(host), ConnectionOwnership::Borrowed);
                        let e = device
                            .invoke_async(CatalogRequest::SwitchOpenAll)
                            .await
                            .unwrap_err();
                        if !matches!(plan, Plan::Predicate) {
                            assert_eq!(
                                device
                                    .invoke_async(CatalogRequest::SwitchOpenAll)
                                    .await
                                    .unwrap_err()
                                    .kind,
                                ErrorKind::SessionNeedsRecovery
                            );
                        }
                        e
                    } else {
                        tokio::task::spawn_blocking(move || {
                            let mut device =
                                Device::new(engine, Box::new(host), ConnectionOwnership::Borrowed);
                            let e = device.invoke(CatalogRequest::SwitchOpenAll).unwrap_err();
                            if !matches!(plan, Plan::Predicate) {
                                assert_eq!(
                                    device
                                        .invoke(CatalogRequest::SwitchOpenAll)
                                        .unwrap_err()
                                        .kind,
                                    ErrorKind::SessionNeedsRecovery
                                );
                            }
                            e
                        })
                        .await
                        .unwrap()
                    }
                }
            });
            host.gate.entered();
            std::thread::sleep(Duration::from_millis(30));
            assert!(!task.is_finished());
            host.gate.release();
            assert_eq!(task.await.unwrap().kind, ErrorKind::Timeout);
            assert!(!host.events.lock().unwrap().iter().any(|m| m == "forbidden"));
        }
    }
}

// Untouched admission has no successful transfer to complete or result to fail.
// Exercise a hostile lease whose notifications are observable, independently of
// the coordinator's separate "started" protection.
mod untouched {
    use super::*;
    use std::sync::atomic::{AtomicBool, AtomicUsize, Ordering};
    #[derive(Clone, Default)]
    struct Port {
        gate: Arc<Gate>,
        completes: Arc<AtomicUsize>,
        failed: Arc<AtomicBool>,
    }
    struct Lease(Port);
    impl TransactionLease for Lease {
        fn complete(&mut self) -> Result<()> {
            self.0.completes.fetch_add(1, Ordering::SeqCst);
            Ok(())
        }
        fn fail(&mut self) {
            self.0.failed.store(true, Ordering::SeqCst);
        }
        fn settle(&mut self, _: Duration) -> Result<()> {
            self.0.gate.wait();
            Ok(())
        }
        #[cfg(feature = "async")]
        fn settle_async(&mut self, _: Duration) -> DriverFuture<'_, ()> {
            Box::pin(async move {
                self.0.gate.wait_async().await;
                Ok(())
            })
        }
    }
    impl MessageIo for Port {
        fn begin_transaction(&mut self, _: bool) -> Result<Option<Box<dyn TransactionLease>>> {
            Ok(Some(Box::new(Lease(self.clone()))))
        }
        fn write(&mut self, _: &str) -> Result<()> {
            panic!("untouched plan wrote a message")
        }
        fn query(&mut self, _: &str) -> Result<String> {
            panic!("untouched plan queried")
        }
        fn close(&mut self) -> Result<()> {
            Ok(())
        }
    }
    impl Connector for Port {
        fn open(&self, _: &OpenContext<'_>) -> Result<Box<dyn MessageIo>> {
            Ok(Box::new(self.clone()))
        }
    }
    #[cfg(feature = "async")]
    impl AsyncMessageIo for Port {
        fn begin_transaction<'a>(
            &'a mut self,
            _: bool,
        ) -> DriverFuture<'a, Option<Box<dyn TransactionLease>>> {
            Box::pin(async move {
                Ok(Some(
                    Box::new(Lease(self.clone())) as Box<dyn TransactionLease>
                ))
            })
        }
        fn write<'a>(&'a mut self, _: &'a str) -> DriverFuture<'a, ()> {
            panic!("untouched plan wrote asynchronously")
        }
        fn query<'a>(&'a mut self, _: &'a str) -> DriverFuture<'a, String> {
            panic!("untouched plan queried asynchronously")
        }
        fn close(&mut self) -> Result<()> {
            Ok(())
        }
    }
    #[cfg(feature = "async")]
    impl AsyncConnector for Port {
        fn open<'a>(&'a self, _: &'a OpenContext<'_>) -> DriverFuture<'a, Box<dyn AsyncMessageIo>> {
            Box::pin(async move { Ok(Box::new(self.clone()) as Box<dyn AsyncMessageIo>) })
        }
    }
    struct Local {
        settle: bool,
        used: AtomicBool,
        gate: Arc<Gate>,
        invalidated: Arc<AtomicBool>,
    }
    impl Engine for Local {
        type Check = ();
        fn operations(&self) -> BTreeSet<Operation> {
            [Operation::Catalog(CatalogOperation::SwitchOpenAll)].into()
        }
        fn prepare(&self, _: &CatalogRequest) -> Result<Vec<Step<()>>> {
            Ok(if self.settle {
                if self.used.swap(true, Ordering::SeqCst) {
                    vec![]
                } else {
                    vec![Step::Settle(Duration::from_secs(60))]
                }
            } else {
                vec![Step::When {
                    condition: (),
                    step: Box::new(Step::Write("forbidden".into())),
                }]
            })
        }
        fn should_run(&self, _: &()) -> Result<bool> {
            if self.used.swap(true, Ordering::SeqCst) {
                return Ok(false);
            }
            self.gate.wait();
            Err(DriverError::new(
                ErrorKind::InvalidArgument,
                "local refusal",
            ))
        }
        fn decode(&self, _: (), _: &str) -> Result<Option<CatalogReply>> {
            unreachable!()
        }
        fn invalidate(&mut self) {
            self.invalidated.store(true, Ordering::SeqCst);
        }
    }
    fn local(settle: bool, port: &Port) -> Local {
        Local {
            settle,
            used: AtomicBool::new(false),
            gate: port.gate.clone(),
            invalidated: Arc::default(),
        }
    }
    #[test]
    fn local_refusal_and_scoped_cancel_never_complete_or_fail_untouched_lease() {
        for (settle, cancel) in [(false, false), (false, true), (true, true)] {
            let port = Port::default();
            let engine = local(settle, &port);
            let invalidated = engine.invalidated.clone();
            let flag = CancellationFlag::default();
            let thread = std::thread::spawn({
                let (port, flag) = (port.clone(), flag.clone());
                move || {
                    let mut d = Device::new(
                        engine,
                        Box::new(port.clone()),
                        ConnectionOwnership::Borrowed,
                    );
                    let e = {
                        let _scope = flag.enter();
                        d.invoke(CatalogRequest::SwitchOpenAll).unwrap_err()
                    };
                    assert_eq!(port.completes.load(Ordering::SeqCst), 0);
                    assert!(!port.failed.load(Ordering::SeqCst));
                    assert_eq!(
                        d.invoke(CatalogRequest::SwitchOpenAll).unwrap(),
                        CatalogReply::Unit
                    );
                    assert_eq!(port.completes.load(Ordering::SeqCst), 1);
                    e.kind
                }
            });
            port.gate.entered();
            if cancel {
                flag.cancel();
            }
            assert!(!thread.is_finished());
            port.gate.release();
            assert_eq!(
                thread.join().unwrap(),
                if cancel {
                    ErrorKind::CancelledBeforeDispatch
                } else {
                    ErrorKind::InvalidArgument
                }
            );
            assert!(!invalidated.load(Ordering::SeqCst));
        }
    }
    #[cfg(feature = "async")]
    #[test]
    fn native_local_refusal_and_scoped_cancel_preserve_untouched_lease() {
        for (settle, cancel) in [(false, false), (false, true), (true, true)] {
            let port = Port::default();
            let engine = local(settle, &port);
            let invalidated = engine.invalidated.clone();
            let flag = CancellationFlag::default();
            let thread = std::thread::spawn({
                let (port, flag) = (port.clone(), flag.clone());
                move || {
                    tokio::runtime::Builder::new_current_thread()
                        .enable_time()
                        .build()
                        .unwrap()
                        .block_on(async move {
                            let mut d = instrument_scpi::procedural::AsyncDevice::new(
                                engine,
                                Box::new(port.clone()),
                                ConnectionOwnership::Borrowed,
                            );
                            let e = {
                                let _scope = flag.enter();
                                d.invoke_async(CatalogRequest::SwitchOpenAll)
                                    .await
                                    .unwrap_err()
                            };
                            assert_eq!(port.completes.load(Ordering::SeqCst), 0);
                            assert!(!port.failed.load(Ordering::SeqCst));
                            assert_eq!(
                                d.invoke_async(CatalogRequest::SwitchOpenAll).await.unwrap(),
                                CatalogReply::Unit
                            );
                            assert_eq!(port.completes.load(Ordering::SeqCst), 1);
                            e.kind
                        })
                }
            });
            port.gate.entered();
            if cancel {
                flag.cancel();
            }
            assert!(!thread.is_finished());
            port.gate.release();
            assert_eq!(
                thread.join().unwrap(),
                if cancel {
                    ErrorKind::CancelledBeforeDispatch
                } else {
                    ErrorKind::InvalidArgument
                }
            );
            assert!(!invalidated.load(Ordering::SeqCst));
        }
    }
    #[test]
    fn coordinated_sync_settle_types_untouched_caller_and_generation_cancellation() {
        use instrument_scpi::coordination::*;
        for caller in [true, false] {
            let board = BusCoordinator::default();
            let key = BusKey {
                provider: "untouched-settle".into(),
                board: 0,
            };
            board.register_bus(key.clone(), None).unwrap();
            let candidate = Candidate {
                endpoint: Endpoint {
                    scheme: "scpi".into(),
                    address: "local".into(),
                },
                identity: Identity::default(),
            };
            let required = BTreeSet::new();
            let context = OpenContext {
                candidate: &candidate,
                required: &required,
                ownership: ConnectionOwnership::Borrowed,
            };
            let address = DeviceAddress {
                primary: 1,
                secondary: None,
            };
            let connector = CoordinatedConnector::new(
                Arc::new(Port::default()),
                board.clone(),
                vec![BusBinding {
                    endpoint: candidate.endpoint.clone(),
                    bus: key.clone(),
                    device: address,
                }],
            )
            .unwrap();
            let mut io = connector.open(&context).unwrap();
            let mut lease = io.begin_transaction(false).unwrap().unwrap();
            let flag = CancellationFlag::default();
            let scope = flag.enter();
            if caller {
                flag.cancel();
            } else {
                board.cancel_bus(&key).unwrap();
            }
            assert_eq!(
                lease.settle(Duration::from_secs(60)).unwrap_err().kind,
                ErrorKind::CancelledBeforeDispatch
            );
            drop(scope);
            drop(lease);
            assert!(!board.snapshot(&key).unwrap().active);
            assert!(!board.needs_recovery(&key, address).unwrap());
            io.begin_transaction(false)
                .unwrap()
                .unwrap()
                .complete()
                .unwrap();
        }
    }
    #[cfg(feature = "async")]
    #[tokio::test]
    async fn coordinated_native_settle_generation_cancel_releases_untouched_lease() {
        use instrument_scpi::coordination::*;
        let board = BusCoordinator::default();
        let key = BusKey {
            provider: "native-untouched-settle".into(),
            board: 0,
        };
        board.register_bus(key.clone(), None).unwrap();
        let candidate = Candidate {
            endpoint: Endpoint {
                scheme: "scpi".into(),
                address: "local".into(),
            },
            identity: Identity::default(),
        };
        let required = BTreeSet::new();
        let context = OpenContext {
            candidate: &candidate,
            required: &required,
            ownership: ConnectionOwnership::Borrowed,
        };
        let address = DeviceAddress {
            primary: 1,
            secondary: None,
        };
        let connector = CoordinatedAsyncConnector::new(
            Arc::new(Port::default()),
            board.clone(),
            vec![BusBinding {
                endpoint: candidate.endpoint.clone(),
                bus: key.clone(),
                device: address,
            }],
        )
        .unwrap();
        let mut io = connector.open(&context).await.unwrap();
        let mut lease = io.begin_transaction(false).await.unwrap().unwrap();
        // Poll into the native settle before advancing the board generation.
        let mut pending = lease.settle_async(Duration::from_secs(60));
        assert!(
            std::future::poll_fn(|cx| std::task::Poll::Ready(pending.as_mut().poll(cx)))
                .await
                .is_pending()
        );
        board.cancel_bus(&key).unwrap();
        assert_eq!(
            pending.await.unwrap_err().kind,
            ErrorKind::CancelledBeforeDispatch
        );
        drop(lease);
        assert!(!board.snapshot(&key).unwrap().active);
        assert!(!board.needs_recovery(&key, address).unwrap());
        io.begin_transaction(false)
            .await
            .unwrap()
            .unwrap()
            .complete()
            .unwrap();
    }
}

mod cancellation_provenance {
    use super::*;
    use std::sync::atomic::{AtomicBool, Ordering};
    struct Plan {
        local: bool,
        used: AtomicBool,
    }
    impl Engine for Plan {
        type Check = ();
        fn operations(&self) -> BTreeSet<Operation> {
            [Operation::Catalog(CatalogOperation::SwitchOpenAll)].into()
        }
        fn prepare(&self, _: &CatalogRequest) -> Result<Vec<Step<()>>> {
            Ok(if self.used.swap(true, Ordering::SeqCst) {
                vec![]
            } else if self.local {
                vec![Step::When {
                    condition: (),
                    step: Box::new(Step::Write("forbidden".into())),
                }]
            } else {
                vec![
                    Step::Write("started".into()),
                    Step::Query("next?".into(), ()),
                ]
            })
        }
        fn should_run(&self, _: &()) -> Result<bool> {
            Err(DriverError::new(
                ErrorKind::CancelledBeforeDispatch,
                "local predicate cancellation",
            ))
        }
        fn decode(&self, _: (), _: &str) -> Result<Option<CatalogReply>> {
            unreachable!()
        }
    }
    #[derive(Clone, Default)]
    struct Port(Arc<Mutex<Vec<String>>>);
    impl MessageIo for Port {
        fn write(&mut self, m: &str) -> Result<()> {
            self.0.lock().unwrap().push(m.into());
            Ok(())
        }
        fn query(&mut self, m: &str) -> Result<String> {
            self.0.lock().unwrap().push(m.into());
            Err(DriverError::new(
                ErrorKind::CancelledBeforeDispatch,
                "next transfer not started",
            ))
        }
        fn close(&mut self) -> Result<()> {
            Ok(())
        }
    }
    #[cfg(feature = "async")]
    impl AsyncMessageIo for Port {
        fn write<'a>(&'a mut self, m: &'a str) -> DriverFuture<'a, ()> {
            Box::pin(async move { MessageIo::write(self, m) })
        }
        fn query<'a>(&'a mut self, m: &'a str) -> DriverFuture<'a, String> {
            Box::pin(async move { MessageIo::query(self, m) })
        }
        fn close(&mut self) -> Result<()> {
            Ok(())
        }
    }
    #[test]
    fn local_before_is_preserved_but_later_transfer_before_is_dispatched_cancellation() {
        for local in [false, true] {
            let port = Port::default();
            let mut d = Device::new(
                Plan {
                    local,
                    used: AtomicBool::new(false),
                },
                Box::new(port.clone()),
                ConnectionOwnership::Borrowed,
            );
            assert_eq!(
                d.invoke(CatalogRequest::SwitchOpenAll).unwrap_err().kind,
                if local {
                    ErrorKind::CancelledBeforeDispatch
                } else {
                    ErrorKind::Cancelled
                }
            );
            if local {
                assert_eq!(
                    d.invoke(CatalogRequest::SwitchOpenAll).unwrap(),
                    CatalogReply::Unit
                );
            } else {
                assert_eq!(
                    d.invoke(CatalogRequest::SwitchOpenAll).unwrap_err().kind,
                    ErrorKind::SessionNeedsRecovery
                );
            }
            assert_eq!(
                *port.0.lock().unwrap(),
                if local {
                    Vec::<String>::new()
                } else {
                    vec!["started".into(), "next?".into()]
                }
            );
        }
    }
    #[cfg(feature = "async")]
    #[tokio::test]
    async fn native_local_before_and_later_transfer_before_retain_operation_provenance() {
        for local in [false, true] {
            let port = Port::default();
            let mut d = instrument_scpi::procedural::AsyncDevice::new(
                Plan {
                    local,
                    used: AtomicBool::new(false),
                },
                Box::new(port.clone()),
                ConnectionOwnership::Borrowed,
            );
            assert_eq!(
                d.invoke_async(CatalogRequest::SwitchOpenAll)
                    .await
                    .unwrap_err()
                    .kind,
                if local {
                    ErrorKind::CancelledBeforeDispatch
                } else {
                    ErrorKind::Cancelled
                }
            );
            if local {
                assert_eq!(
                    d.invoke_async(CatalogRequest::SwitchOpenAll).await.unwrap(),
                    CatalogReply::Unit
                );
            } else {
                assert_eq!(
                    d.invoke_async(CatalogRequest::SwitchOpenAll)
                        .await
                        .unwrap_err()
                        .kind,
                    ErrorKind::SessionNeedsRecovery
                );
            }
            assert_eq!(
                *port.0.lock().unwrap(),
                if local {
                    Vec::<String>::new()
                } else {
                    vec!["started".into(), "next?".into()]
                }
            );
        }
    }
}

#[cfg(feature = "async")]
mod native_drop_proof {
    use super::*;
    use instrument_runtime::*;
    use instrument_scpi::coordination::*;
    struct Leading;
    impl Engine for Leading {
        type Check = ();
        fn operations(&self) -> BTreeSet<Operation> {
            [
                Operation::Catalog(CatalogOperation::SwitchOpenAll),
                Operation::Catalog(CatalogOperation::SwitchChannelIsClosed),
            ]
            .into()
        }
        fn prepare(&self, request: &CatalogRequest) -> Result<Vec<Step<()>>> {
            Ok(match request {
                CatalogRequest::SwitchOpenAll => vec![Step::Settle(Duration::from_secs(60))],
                CatalogRequest::SwitchChannelIsClosed { channel: 1 } => {
                    vec![Step::Query("proof?".into(), ())]
                }
                _ => {
                    return Err(DriverError::new(
                        ErrorKind::UnsupportedOperation,
                        "test inventory",
                    ))
                }
            })
        }
        fn decode(&self, _: (), body: &str) -> Result<Option<CatalogReply>> {
            if body == "1" {
                Ok(Some(CatalogReply::Boolean(true)))
            } else {
                Err(DriverError::new(ErrorKind::Parse, "test state"))
            }
        }
    }
    // A low-level opaque backend must not gain the procedural reuse guarantee
    // merely by reserving the same SDK bus and awaiting unrelated local work.
    struct Opaque {
        io: Box<dyn AsyncMessageIo>,
    }
    impl AsyncCatalogBackend for Opaque {
        fn invoke_async(&mut self, _: CatalogRequest) -> DriverFuture<'_, CatalogReply> {
            Box::pin(async move {
                let mut lease = self.io.begin_transaction(false).await?.unwrap();
                lease.settle_async(Duration::from_secs(60)).await?;
                lease.complete()?;
                Ok(CatalogReply::Unit)
            })
        }
    }
    impl AsyncDeviceBackend for Opaque {
        fn operations(&self) -> BTreeSet<Operation> {
            Leading.operations()
        }
        fn catalog(&mut self) -> Option<&mut dyn AsyncCatalogBackend> {
            Some(self)
        }
        fn close(&mut self) -> Result<()> {
            self.io.close()
        }
    }
    struct Delegating {
        inner: instrument_scpi::procedural::AsyncDevice<Leading>,
        changed: bool,
    }
    impl AsyncCatalogBackend for Delegating {
        fn invoke_async(&mut self, request: CatalogRequest) -> DriverFuture<'_, CatalogReply> {
            Box::pin(async move {
                self.changed = true;
                self.inner.invoke_async(request).await
            })
        }
    }
    impl AsyncDeviceBackend for Delegating {
        fn operations(&self) -> BTreeSet<Operation> {
            self.inner.operations()
        }
        fn catalog(&mut self) -> Option<&mut dyn AsyncCatalogBackend> {
            Some(self)
        }
        fn close(&mut self) -> Result<()> {
            self.inner.close()
        }
    }
    struct Factory {
        native: Arc<dyn AsyncConnector>,
        opaque: u8,
    }
    impl DriverFactory for Factory {
        fn descriptor(&self) -> DriverDescriptor {
            DriverDescriptor {
                id: "test.drop-proof".into(),
                contract_major: CONTRACT_MAJOR,
                rules: vec![MatchRule::ExactIdentity {
                    scheme: "scpi".into(),
                    manufacturer: "Example".into(),
                    model: "Drop".into(),
                }],
                operations: Leading.operations(),
            }
        }
        fn execution_modes(&self) -> BTreeSet<ExecutionMode> {
            [ExecutionMode::NativeAsync].into()
        }
        fn open(&self, _: &OpenContext<'_>) -> Result<Box<dyn DeviceBackend>> {
            Err(DriverError::new(
                ErrorKind::UnsupportedExecutionMode,
                "native proof only",
            ))
        }
        fn open_native<'a>(
            &'a self,
            c: &'a OpenContext<'_>,
        ) -> DriverFuture<'a, Box<dyn AsyncDeviceBackend>> {
            Box::pin(async move {
                let io = self.native.open(c).await?;
                Ok(match self.opaque {
                    1 => Box::new(Opaque { io }) as Box<dyn AsyncDeviceBackend>,
                    mode => {
                        let inner =
                            instrument_scpi::procedural::AsyncDevice::new(Leading, io, c.ownership);
                        if mode == 2 {
                            Box::new(Delegating {
                                inner,
                                changed: false,
                            }) as Box<dyn AsyncDeviceBackend>
                        } else {
                            Box::new(inner) as Box<dyn AsyncDeviceBackend>
                        }
                    }
                })
            })
        }
    }
    #[tokio::test]
    async fn immediate_admission_drop_preserves_only_verified_procedural_execution() {
        for opaque in [0, 1, 2] {
            let (_, mut host) = fixture(Plan::Guard, None);
            host.hold_query = false;
            let board = BusCoordinator::default();
            let key = BusKey {
                provider: "native-drop-proof".into(),
                board: 0,
            };
            board.register_bus(key.clone(), None).unwrap();
            let candidate = Candidate {
                endpoint: Endpoint {
                    scheme: "scpi".into(),
                    address: "alpha".into(),
                },
                identity: Identity::default(),
            };
            let address = DeviceAddress {
                primary: 1,
                secondary: None,
            };
            let source = Arc::new(
                CoordinatedAsyncConnector::new(
                    Arc::new(host.clone()),
                    board.clone(),
                    vec![BusBinding {
                        endpoint: candidate.endpoint.clone(),
                        bus: key.clone(),
                        device: address,
                    }],
                )
                .unwrap(),
            );
            let registry = DriverRegistry::new(vec![Arc::new(Factory {
                native: source,
                opaque,
            }) as Arc<dyn DriverFactory>])
            .unwrap();
            let h = registry
                .open_native(
                    &candidate,
                    &Selection {
                        driver_id: Some("test.drop-proof".into()),
                        ..Default::default()
                    },
                    &BTreeSet::new(),
                    ConnectionOwnership::Owned,
                )
                .await
                .unwrap();
            assert!(!board.snapshot(&key).unwrap().active);
            assert!(!h.recovery_required());
            let mut pending = h.invoke_async(CatalogRequest::SwitchOpenAll);
            std::future::poll_fn(|cx| {
                assert!(pending.as_mut().poll(cx).is_pending());
                std::task::Poll::Ready(())
            })
            .await;
            let snapshot = board.snapshot(&key).unwrap();
            assert!(snapshot.active);
            assert_eq!(snapshot.pending, 0);
            assert!(host.events.lock().unwrap().is_empty());
            drop(pending);
            assert!(!board.snapshot(&key).unwrap().active);
            assert!(!board.needs_recovery(&key, address).unwrap());
            assert!(host.events.lock().unwrap().is_empty());
            assert_eq!(h.recovery_required(), opaque != 0);
            if opaque != 0 {
                assert_eq!(
                    h.invoke_async(CatalogRequest::SwitchChannelIsClosed { channel: 1 })
                        .await
                        .unwrap_err()
                        .kind,
                    ErrorKind::SessionNeedsRecovery
                );
            } else {
                assert_eq!(
                    h.invoke_async(CatalogRequest::SwitchChannelIsClosed { channel: 1 })
                        .await
                        .unwrap(),
                    CatalogReply::Boolean(true)
                );
                assert!(!h.recovery_required());
            }
            assert_eq!(
                *host.events.lock().unwrap(),
                if opaque == 0 {
                    vec!["proof?".to_string()]
                } else {
                    vec![]
                }
            );
            h.close(false).await.unwrap();
        }
    }
}
