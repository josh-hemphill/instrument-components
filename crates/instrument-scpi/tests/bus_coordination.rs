use instrument_api::{catalog::*, *};
use instrument_scpi::{
    coordination::*,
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
    state: Mutex<(bool, bool)>,
    changed: Condvar,
}
impl Gate {
    fn enter_and_wait(&self) -> Result<()> {
        let mut s = self.state.lock().unwrap();
        s.0 = true;
        self.changed.notify_all();
        let start = Instant::now();
        while !s.1 {
            let Some(left) = Duration::from_secs(5).checked_sub(start.elapsed()) else {
                return Err(DriverError::new(ErrorKind::Timeout, "test host deadline"));
            };
            s = self.changed.wait_timeout(s, left).unwrap().0;
        }
        Ok(())
    }
    fn entered(&self) {
        let mut s = self.state.lock().unwrap();
        let start = Instant::now();
        while !s.0 {
            let left = Duration::from_secs(5)
                .checked_sub(start.elapsed())
                .expect("host never entered");
            s = self.changed.wait_timeout(s, left).unwrap().0;
        }
    }
    fn release(&self) {
        self.state.lock().unwrap().1 = true;
        self.changed.notify_all();
    }
}
#[derive(Default)]
struct Host {
    events: Mutex<Vec<String>>,
    blocked: Gate,
    closes: std::sync::atomic::AtomicUsize,
    fail_close: std::sync::atomic::AtomicBool,
}
struct Io {
    host: Arc<Host>,
    name: String,
}
struct Source(Arc<Host>);
impl Connector for Source {
    fn open(&self, c: &OpenContext<'_>) -> Result<Box<dyn MessageIo>> {
        Ok(Box::new(Io {
            host: self.0.clone(),
            name: c.candidate.endpoint.address.clone(),
        }))
    }
}
impl MessageIo for Io {
    fn capabilities(&self) -> MessageCapabilities {
        MessageCapabilities {
            addressed_clear: true,
            ..Default::default()
        }
    }
    fn write(&mut self, m: &str) -> Result<()> {
        self.host
            .events
            .lock()
            .unwrap()
            .push(format!("{}:{m}", self.name));
        Ok(())
    }
    fn query(&mut self, m: &str) -> Result<String> {
        self.write(m)?;
        if self.name == "alpha" {
            self.host.blocked.enter_and_wait()?;
        }
        Ok("1".into())
    }
    fn device_clear(&mut self) -> Result<()> {
        self.write("SDC")
    }
    fn close(&mut self) -> Result<()> {
        self.host
            .closes
            .fetch_add(1, std::sync::atomic::Ordering::SeqCst);
        if self
            .host
            .fail_close
            .swap(false, std::sync::atomic::Ordering::SeqCst)
        {
            Err(DriverError::new(
                ErrorKind::Transport,
                "injected native close failure",
            ))
        } else {
            Ok(())
        }
    }
}
struct Plan;
impl Engine for Plan {
    type Check = ();
    fn operations(&self) -> BTreeSet<Operation> {
        [Operation::Catalog(CatalogOperation::SwitchOpenAll)].into()
    }
    fn prepare(&self, _: &CatalogRequest) -> Result<Vec<Step<()>>> {
        Ok(vec![
            Step::Write("begin".into()),
            Step::Query("query".into(), ()),
            Step::Write("end".into()),
        ])
    }
    fn decode(&self, _: (), b: &str) -> Result<Option<CatalogReply>> {
        assert_eq!(b, "1");
        Ok(None)
    }
}
fn key(board: u32) -> BusKey {
    BusKey {
        provider: "test-controller".into(),
        board,
    }
}
fn address(primary: u8) -> DeviceAddress {
    DeviceAddress {
        primary,
        secondary: None,
    }
}
fn binding(name: &str, board: u32, primary: u8) -> BusBinding {
    BusBinding {
        endpoint: Endpoint {
            scheme: "scpi".into(),
            address: name.into(),
        },
        bus: key(board),
        device: address(primary),
    }
}
fn connector(c: BusCoordinator, h: Arc<Host>) -> CoordinatedConnector {
    CoordinatedConnector::new(
        Arc::new(Source(h)),
        c,
        vec![
            binding("alpha", 0, 1),
            binding("beta", 0, 2),
            binding("alias", 0, 1),
            binding("gamma", 1, 1),
        ],
    )
    .unwrap()
}
fn open(c: &CoordinatedConnector, name: &str) -> Box<dyn MessageIo> {
    let candidate = Candidate {
        endpoint: Endpoint {
            scheme: "scpi".into(),
            address: name.into(),
        },
        identity: Identity::default(),
    };
    c.open(&OpenContext {
        candidate: &candidate,
        ownership: ConnectionOwnership::Owned,
        required: &BTreeSet::new(),
    })
    .unwrap()
}
fn run(io: Box<dyn MessageIo>) -> Result<CatalogReply> {
    Device::new(Plan, io, ConnectionOwnership::Owned).invoke(CatalogRequest::SwitchOpenAll)
}
fn wait(mut predicate: impl FnMut() -> bool) {
    let start = Instant::now();
    while !predicate() {
        assert!(
            start.elapsed() < Duration::from_secs(5),
            "state transition absent"
        );
        std::thread::yield_now();
    }
}
fn coordinator(clear: Option<Arc<dyn InterfaceClear>>) -> BusCoordinator {
    let c = BusCoordinator::default();
    c.register_bus(key(0), clear).unwrap();
    c.register_bus(key(1), None).unwrap();
    c
}
#[test]
fn transaction_steps_share_board_ownership_while_other_boards_progress() {
    let c = coordinator(None);
    let h = Arc::new(Host::default());
    let source = connector(c.clone(), h.clone());
    let alpha = open(&source, "alpha");
    let beta = open(&source, "beta");
    let gamma = open(&source, "gamma");
    let a = std::thread::spawn(|| run(alpha));
    h.blocked.entered();
    let b = std::thread::spawn(|| run(beta));
    wait(|| c.snapshot(&key(0)).unwrap().pending == 1);
    run(gamma).unwrap();
    assert!(!h
        .events
        .lock()
        .unwrap()
        .iter()
        .any(|e| e.starts_with("beta:")));
    h.blocked.release();
    a.join().unwrap().unwrap();
    b.join().unwrap().unwrap();
    let events = h.events.lock().unwrap();
    let end = events.iter().position(|e| e == "alpha:end").unwrap();
    let begin = events.iter().position(|e| e == "beta:begin").unwrap();
    assert!(end < begin);
}
#[test]
fn bus_cancel_removes_queued_work_and_quarantines_alias_until_addressed_recovery() {
    let c = coordinator(None);
    let h = Arc::new(Host::default());
    let source = connector(c.clone(), h.clone());
    let alpha = open(&source, "alpha");
    let beta = open(&source, "beta");
    let a = std::thread::spawn(|| run(alpha));
    h.blocked.entered();
    let b = std::thread::spawn(|| run(beta));
    wait(|| c.snapshot(&key(0)).unwrap().pending == 1);
    c.cancel_bus(&key(0)).unwrap();
    assert_eq!(
        b.join().unwrap().unwrap_err().kind,
        ErrorKind::CancelledBeforeDispatch
    );
    h.blocked.release();
    assert_eq!(a.join().unwrap().unwrap_err().kind, ErrorKind::Cancelled);
    assert!(!h
        .events
        .lock()
        .unwrap()
        .iter()
        .any(|e| e == "alpha:end" || e.starts_with("beta:")));
    let mut alias = open(&source, "alias");
    assert!(
        matches!(alias.begin_transaction(false),Err(e) if e.kind==ErrorKind::SessionNeedsRecovery)
    );
    run(open(&source, "beta")).unwrap();
    let mut lease = alias.begin_transaction(true).unwrap().unwrap();
    let context = lease.context().unwrap();
    let scope = context.enter();
    alias.device_clear().unwrap();
    lease.complete().unwrap();
    drop(scope);
    drop(lease);
    run(alias).unwrap();
    assert!(!c.needs_recovery(&key(0), address(1)).unwrap());
}
struct Clear {
    host: Arc<Host>,
    gate: Gate,
    fail: bool,
}
impl InterfaceClear for Clear {
    fn clear_interface(&self, _: Duration) -> Result<()> {
        self.host.events.lock().unwrap().push("IFC".into());
        self.gate.enter_and_wait()?;
        if self.fail {
            Err(DriverError::new(
                ErrorKind::Transport,
                "injected IFC failure",
            ))
        } else {
            Ok(())
        }
    }
}
#[test]
fn abort_reserves_admission_across_drain_and_ifc() {
    let h = Arc::new(Host::default());
    let clear = Arc::new(Clear {
        host: h.clone(),
        gate: Gate::default(),
        fail: false,
    });
    let c = coordinator(Some(clear.clone()));
    let source = connector(c.clone(), h.clone());
    let a = std::thread::spawn({
        let io = open(&source, "alpha");
        move || run(io)
    });
    h.blocked.entered();
    let abort = std::thread::spawn({
        let c = c.clone();
        move || c.abort_bus(&key(0), Duration::from_secs(5))
    });
    wait(|| c.snapshot(&key(0)).unwrap().fenced);
    let b = std::thread::spawn({
        let io = open(&source, "beta");
        move || run(io)
    });
    wait(|| c.snapshot(&key(0)).unwrap().pending == 1);
    h.blocked.release();
    assert_eq!(a.join().unwrap().unwrap_err().kind, ErrorKind::Cancelled);
    clear.gate.entered();
    assert!(!h
        .events
        .lock()
        .unwrap()
        .iter()
        .any(|e| e.starts_with("beta:")));
    clear.gate.release();
    abort.join().unwrap().unwrap();
    b.join().unwrap().unwrap();
    let events = h.events.lock().unwrap();
    assert!(
        events.iter().position(|e| e == "IFC").unwrap()
            < events.iter().position(|e| e == "beta:begin").unwrap()
    );
    assert!(c.needs_recovery(&key(0), address(1)).unwrap());
}
#[test]
fn unsupported_abort_does_not_cancel_and_failed_ifc_blocks_reentry() {
    let c = coordinator(None);
    assert_eq!(
        c.abort_bus(&key(0), Duration::from_secs(1))
            .unwrap_err()
            .kind,
        ErrorKind::UnsupportedOperation
    );
    assert_eq!(c.snapshot(&key(0)).unwrap().generation, 0);
    let h = Arc::new(Host::default());
    let clear = Arc::new(Clear {
        host: h.clone(),
        gate: Gate::default(),
        fail: true,
    });
    clear.gate.release();
    let c = coordinator(Some(clear));
    assert_eq!(
        c.abort_bus(&key(0), Duration::from_secs(1))
            .unwrap_err()
            .kind,
        ErrorKind::Transport
    );
    assert!(c.snapshot(&key(0)).unwrap().failed);
    let source = connector(c, h);
    assert_eq!(
        run(open(&source, "beta")).unwrap_err().kind,
        ErrorKind::SessionNeedsRecovery
    );
}
#[test]
fn abort_timeout_keeps_native_ownership_until_it_drains() {
    let h = Arc::new(Host::default());
    let clear = Arc::new(Clear {
        host: h.clone(),
        gate: Gate::default(),
        fail: false,
    });
    let c = coordinator(Some(clear));
    let source = connector(c.clone(), h.clone());
    let a = std::thread::spawn({
        let io = open(&source, "alpha");
        move || run(io)
    });
    h.blocked.entered();
    assert_eq!(
        c.abort_bus(&key(0), Duration::from_millis(2))
            .unwrap_err()
            .kind,
        ErrorKind::Timeout
    );
    assert!(c.snapshot(&key(0)).unwrap().active);
    assert!(c.snapshot(&key(0)).unwrap().failed);
    assert!(!h.events.lock().unwrap().iter().any(|e| e == "IFC"));
    h.blocked.release();
    assert_eq!(a.join().unwrap().unwrap_err().kind, ErrorKind::Cancelled);
    assert!(!c.snapshot(&key(0)).unwrap().active);
}
#[test]
fn no_payload_outside_lease_and_nested_lease_fails_without_deadlock() {
    let c = coordinator(None);
    let h = Arc::new(Host::default());
    let source = connector(c, h.clone());
    let mut io = open(&source, "beta");
    assert_eq!(
        io.write("forbidden").unwrap_err().kind,
        ErrorKind::DriverContractViolation
    );
    let mut lease = io.begin_transaction(false).unwrap().unwrap();
    assert!(
        matches!(io.begin_transaction(false),Err(e) if e.kind==ErrorKind::DriverContractViolation)
    );
    lease.complete().unwrap();
    drop(lease);
    assert!(h.events.lock().unwrap().is_empty());
}

// Transfer completion is deliberately separated from transaction commit. The
// calling thread is the deterministic barrier: cancellation happens only after
// the complete response has returned, before Complete observes the generation.
#[test]
fn cancellation_after_response_before_commit_withholds_success_and_quarantines_device() {
    let c = coordinator(None);
    let h = Arc::new(Host::default());
    let source = connector(c.clone(), h.clone());
    let mut io = open(&source, "beta");
    let mut lease = io.begin_transaction(false).unwrap().unwrap();
    {
        let _scope = lease.context().unwrap().enter();
        assert_eq!(io.query("query").unwrap(), "1");
    }
    c.cancel_bus(&key(0)).unwrap();
    assert_eq!(lease.complete().unwrap_err().kind, ErrorKind::Cancelled);
    drop(lease);
    assert!(c.needs_recovery(&key(0), address(2)).unwrap());
    h.blocked.release();
    run(open(&source, "alpha")).unwrap();
    assert_eq!(
        io.begin_transaction(false).err().unwrap().kind,
        ErrorKind::SessionNeedsRecovery
    );
    let mut recovery = io.begin_transaction(true).unwrap().unwrap();
    {
        let _scope = recovery.context().unwrap().enter();
        io.device_clear().unwrap();
        recovery.complete().unwrap();
    }
    drop(recovery);
    assert!(!c.needs_recovery(&key(0), address(2)).unwrap());
    run(io).unwrap();
}
struct RetryClear(std::sync::atomic::AtomicUsize);
impl InterfaceClear for RetryClear {
    fn clear_interface(&self, _: Duration) -> Result<()> {
        if self.0.fetch_add(1, std::sync::atomic::Ordering::SeqCst) == 0 {
            Err(DriverError::new(ErrorKind::Transport, "first IFC fails"))
        } else {
            Ok(())
        }
    }
}
#[test]
fn successful_ifc_retry_restores_board_but_not_device_quarantine() {
    let c = coordinator(Some(Arc::new(RetryClear(
        std::sync::atomic::AtomicUsize::new(0),
    ))));
    let h = Arc::new(Host::default());
    let source = connector(c.clone(), h);
    let mut io = open(&source, "beta");
    let lease = io.begin_transaction(false).unwrap().unwrap();
    {
        let _scope = lease.context().unwrap().enter();
        io.write("started").unwrap();
    }
    drop(lease); // unfinished mutating transaction poisons only this device
    assert_eq!(
        c.abort_bus(&key(0), Duration::from_secs(1))
            .unwrap_err()
            .kind,
        ErrorKind::Transport
    );
    assert!(c.snapshot(&key(0)).unwrap().failed);
    assert_eq!(
        io.begin_transaction(true).err().unwrap().kind,
        ErrorKind::SessionNeedsRecovery
    );
    c.abort_bus(&key(0), Duration::from_secs(1)).unwrap();
    assert!(!c.snapshot(&key(0)).unwrap().failed);
    assert!(c.needs_recovery(&key(0), address(2)).unwrap());
    let mut lease = io.begin_transaction(true).unwrap().unwrap();
    {
        let _scope = lease.context().unwrap().enter();
        io.device_clear().unwrap();
        lease.complete().unwrap();
    }
    drop(lease);
    run(io).unwrap();
}

#[test]
fn close_failure_retires_once_releases_alias_and_requires_addressed_recovery() {
    let c = coordinator(None);
    let h = Arc::new(Host::default());
    let source = connector(c.clone(), h.clone());
    h.fail_close
        .store(true, std::sync::atomic::Ordering::SeqCst);
    let mut first = open(&source, "alpha");
    assert_eq!(first.close().unwrap_err().kind, ErrorKind::Transport);
    first.close().unwrap();
    assert_eq!(h.closes.load(std::sync::atomic::Ordering::SeqCst), 1);
    let mut alias = open(&source, "alias");
    assert_eq!(
        alias.begin_transaction(false).err().unwrap().kind,
        ErrorKind::SessionNeedsRecovery
    );
    let mut lease = alias.begin_transaction(true).unwrap().unwrap();
    {
        let _scope = lease.context().unwrap().enter();
        alias.device_clear().unwrap();
        lease.complete().unwrap();
    }
    drop(lease);
    assert!(!c.needs_recovery(&key(0), address(1)).unwrap());
    alias.close().unwrap();
    assert_eq!(h.closes.load(std::sync::atomic::Ordering::SeqCst), 2);
}

#[cfg(feature = "async")]
struct ReadyAsyncIo(Io);
#[cfg(feature = "async")]
impl AsyncConnector for Source {
    fn open<'a>(&'a self, c: &'a OpenContext<'_>) -> DriverFuture<'a, Box<dyn AsyncMessageIo>> {
        // Native test traffic uses beta, a nonblocking synthetic endpoint.
        Box::pin(async move {
            Ok(Box::new(ReadyAsyncIo(Io {
                host: self.0.clone(),
                name: c.candidate.endpoint.address.clone(),
            })) as Box<dyn AsyncMessageIo>)
        })
    }
}
#[cfg(feature = "async")]
impl AsyncMessageIo for ReadyAsyncIo {
    fn capabilities(&self) -> MessageCapabilities {
        self.0.capabilities()
    }
    fn write<'a>(&'a mut self, m: &'a str) -> DriverFuture<'a, ()> {
        Box::pin(async move { self.0.write(m) })
    }
    fn query<'a>(&'a mut self, m: &'a str) -> DriverFuture<'a, String> {
        Box::pin(async move {
            assert_ne!(self.0.name, "alpha");
            self.0.query(m)
        })
    }
    fn close(&mut self) -> Result<()> {
        self.0.close()
    }
}
#[cfg(feature = "async")]
#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn independent_registries_mix_sync_native_and_worker_on_one_board() -> Result<()> {
    use instrument_runtime::*;
    let c = coordinator(None);
    let h = Arc::new(Host::default());
    let profile = Profile::new(
        "synthetic.shared-board",
        None,
        None,
        vec![instrument_scpi::Plan::new(
            CatalogOperation::SwitchOpenAll,
            vec![
                instrument_scpi::Step {
                    command: "begin".into(),
                    response: ResponseRole::Write,
                    when: None,
                },
                instrument_scpi::Step {
                    command: "query?".into(),
                    response: ResponseRole::Completion,
                    when: None,
                },
                instrument_scpi::Step {
                    command: "end".into(),
                    response: ResponseRole::Write,
                    when: None,
                },
            ],
        )],
    )?;
    let registry = || {
        DriverRegistry::new(vec![Arc::new(
            ScpiFactory::new(
                profile.clone(),
                "scpi",
                Arc::new(CoordinatedConnector::new(
                    Arc::new(Source(h.clone())),
                    c.clone(),
                    vec![
                        binding("alpha", 0, 1),
                        binding("beta", 0, 2),
                        binding("delta", 0, 3),
                        binding("gamma", 1, 1),
                    ],
                )?),
            )
            .with_native_connector(Arc::new(CoordinatedAsyncConnector::new(
                Arc::new(Source(h.clone())),
                c.clone(),
                vec![binding("beta", 0, 2)],
            )?)),
        ) as Arc<dyn DriverFactory>])
    };
    let candidate = |name: &str| Candidate {
        endpoint: Endpoint {
            scheme: "scpi".into(),
            address: name.into(),
        },
        identity: Identity::default(),
    };
    let selection = Selection {
        allow_standard_scpi: true,
        ..Default::default()
    };
    let required = BTreeSet::new();
    let alpha = registry()?.open(
        &candidate("alpha"),
        &selection,
        &required,
        ExecutionMode::Sync,
        ConnectionOwnership::Owned,
    )?;
    let beta = registry()?
        .open_native(
            &candidate("beta"),
            &selection,
            &required,
            ConnectionOwnership::Owned,
        )
        .await?;
    let delta = registry()?
        .open_worker(
            &candidate("delta"),
            &selection,
            &required,
            ConnectionOwnership::Owned,
        )
        .await?;
    let gamma = registry()?.open(
        &candidate("gamma"),
        &selection,
        &required,
        ExecutionMode::Sync,
        ConnectionOwnership::Owned,
    )?;
    let first = std::thread::spawn(move || alpha.invoke(CatalogRequest::SwitchOpenAll));
    h.blocked.entered();
    let native = tokio::spawn(async move {
        let result = beta.invoke_async(CatalogRequest::SwitchOpenAll).await;
        beta.close(false).await?;
        result
    });
    wait(|| c.snapshot(&key(0)).unwrap().pending == 1);
    let worker = tokio::spawn(async move {
        let result = delta.invoke_async(CatalogRequest::SwitchOpenAll).await;
        delta.close(false).await?;
        result
    });
    wait(|| c.snapshot(&key(0)).unwrap().pending == 2);
    gamma.invoke(CatalogRequest::SwitchOpenAll)?;
    gamma.close(false)?;
    assert!(!h
        .events
        .lock()
        .unwrap()
        .iter()
        .any(|e| e.starts_with("beta:") || e.starts_with("delta:")));
    h.blocked.release();
    first.join().unwrap()?;
    native.await.unwrap()?;
    worker.await.unwrap()?;
    let events = h.events.lock().unwrap();
    let index = |s: &str| events.iter().position(|e| e == s).unwrap();
    assert!(index("alpha:end") < index("beta:begin"));
    assert!(index("beta:end") < index("delta:begin"));
    Ok(())
}
