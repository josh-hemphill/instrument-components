#![cfg(feature = "async")]
use instrument_api::{catalog::*, *};
use instrument_runtime::*;
use instrument_scpi::{
    coordination::*,
    procedural::{self, Engine, Step},
    *,
};
use std::{
    collections::BTreeSet,
    sync::{
        atomic::{AtomicBool, Ordering},
        Arc, Mutex,
    },
};
#[derive(Default)]
struct State {
    events: Mutex<Vec<String>>,
    fail_read: AtomicBool,
    fail_clear: AtomicBool,
}
#[derive(Clone)]
struct Host(Arc<State>);
struct Io(Arc<State>);
impl Connector for Host {
    fn open(&self, _: &OpenContext<'_>) -> Result<Box<dyn MessageIo>> {
        Ok(Box::new(Io(self.0.clone())))
    }
}
impl AsyncConnector for Host {
    fn open<'a>(&'a self, _: &'a OpenContext<'_>) -> DriverFuture<'a, Box<dyn AsyncMessageIo>> {
        Box::pin(async move { Ok(Box::new(Io(self.0.clone())) as Box<dyn AsyncMessageIo>) })
    }
}
impl Io {
    fn record(&self, m: &str) {
        self.0.events.lock().unwrap().push(m.into());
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
        self.record(m);
        Ok(())
    }
    fn query(&mut self, m: &str) -> Result<String> {
        self.record(m);
        if self.0.fail_read.swap(false, Ordering::SeqCst) {
            Err(DriverError::new(
                ErrorKind::Transport,
                "Incomplete response",
            ))
        } else {
            Ok("1".into())
        }
    }
    fn device_clear(&mut self) -> Result<()> {
        self.record("SDC");
        if self.0.fail_clear.swap(false, Ordering::SeqCst) {
            Err(DriverError::new(ErrorKind::Transport, "Clear failed"))
        } else {
            Ok(())
        }
    }
    fn close(&mut self) -> Result<()> {
        self.record("close");
        Ok(())
    }
}
impl AsyncMessageIo for Io {
    fn capabilities(&self) -> MessageCapabilities {
        MessageIo::capabilities(self)
    }
    fn write<'a>(&'a mut self, m: &'a str) -> DriverFuture<'a, ()> {
        Box::pin(async move { MessageIo::write(self, m) })
    }
    fn query<'a>(&'a mut self, m: &'a str) -> DriverFuture<'a, String> {
        Box::pin(async move { MessageIo::query(self, m) })
    }
    fn device_clear(&mut self) -> DriverFuture<'_, ()> {
        Box::pin(async move { MessageIo::device_clear(self) })
    }
    fn close(&mut self) -> Result<()> {
        MessageIo::close(self)
    }
}
struct Plan;
impl Engine for Plan {
    type Check = ();
    fn operations(&self) -> BTreeSet<Operation> {
        [
            CatalogOperation::SwitchOpenAll,
            CatalogOperation::DeviceClear,
            CatalogOperation::AbortAndReset,
        ]
        .map(Operation::Catalog)
        .into()
    }
    fn prepare(&self, r: &CatalogRequest) -> Result<Vec<Step<()>>> {
        Ok(match r {
            CatalogRequest::SwitchOpenAll => vec![Step::Query("read".into(), ())],
            CatalogRequest::DeviceClear => vec![Step::DeviceClear],
            CatalogRequest::AbortAndReset => vec![Step::DeviceClear, Step::Write("reset".into())],
            _ => {
                return Err(DriverError::new(
                    ErrorKind::UnsupportedOperation,
                    "Synthetic subset",
                ))
            }
        })
    }
    fn decode(&self, _: (), b: &str) -> Result<Option<CatalogReply>> {
        if b == "1" {
            Ok(None)
        } else {
            Err(DriverError::new(ErrorKind::Parse, "Synthetic grammar"))
        }
    }
}
struct Factory(Arc<dyn Connector>, Arc<dyn AsyncConnector>);
impl DriverFactory for Factory {
    fn descriptor(&self) -> DriverDescriptor {
        DriverDescriptor {
            id: "test.recovery".into(),
            contract_major: CONTRACT_MAJOR,
            rules: vec![MatchRule::ExactIdentity {
                scheme: "scpi".into(),
                manufacturer: "Example".into(),
                model: "SYNTHETIC".into(),
            }],
            operations: Plan.operations(),
        }
    }
    fn execution_modes(&self) -> BTreeSet<ExecutionMode> {
        [
            ExecutionMode::Sync,
            ExecutionMode::NativeAsync,
            ExecutionMode::WorkerAsync,
        ]
        .into()
    }
    fn open(&self, c: &OpenContext<'_>) -> Result<Box<dyn DeviceBackend>> {
        Ok(Box::new(procedural::Device::new(
            Plan,
            self.0.open(c)?,
            c.ownership,
        )))
    }
    fn open_native<'a>(
        &'a self,
        c: &'a OpenContext<'_>,
    ) -> DriverFuture<'a, Box<dyn AsyncDeviceBackend>> {
        Box::pin(async move {
            Ok(Box::new(procedural::AsyncDevice::new(
                Plan,
                self.1.open(c).await?,
                c.ownership,
            )) as Box<dyn AsyncDeviceBackend>)
        })
    }
}
enum Handle {
    Sync(DeviceHandle),
    Native(NativeDeviceHandle),
    Worker(WorkerDeviceHandle),
}
impl Handle {
    async fn invoke(&self, r: CatalogRequest) -> Result<CatalogReply> {
        match self {
            Self::Sync(h) => h.invoke(r),
            Self::Native(h) => h.invoke_async(r).await,
            Self::Worker(h) => h.invoke_async(r).await,
        }
    }
    async fn recover(&self) -> Result<()> {
        match self {
            Self::Sync(h) => h.recover(),
            Self::Native(h) => h.recover().await,
            Self::Worker(h) => h.recover().await,
        }
    }
    async fn close(&self) -> Result<()> {
        match self {
            Self::Sync(h) => h.close(false),
            Self::Native(h) => h.close(false).await,
            Self::Worker(h) => h.close(false).await,
        }
    }
}
#[tokio::test]
async fn explicit_recovery_admission_and_failed_clear_preserve_fault_in_all_frontends() -> Result<()>
{
    for mode in 0..3 {
        let state = Arc::new(State::default());
        state.fail_read.store(true, Ordering::SeqCst);
        let host = Arc::new(Host(state.clone()));
        let bus = BusCoordinator::default();
        let key = BusKey {
            provider: "recovery-simulator".into(),
            board: 0,
        };
        bus.register_bus(key.clone(), None)?;
        let endpoint = Endpoint {
            scheme: "scpi".into(),
            address: "example".into(),
        };
        let address = DeviceAddress {
            primary: 1,
            secondary: None,
        };
        let bindings = vec![BusBinding {
            endpoint: endpoint.clone(),
            bus: key.clone(),
            device: address,
        }];
        let factory = Factory(
            Arc::new(CoordinatedConnector::new(
                host.clone(),
                bus.clone(),
                bindings.clone(),
            )?),
            Arc::new(CoordinatedAsyncConnector::new(host, bus.clone(), bindings)?),
        );
        let registry = DriverRegistry::new(vec![Arc::new(factory) as Arc<dyn DriverFactory>])?;
        let candidate = Candidate {
            endpoint,
            identity: Identity::default(),
        };
        let selection = Selection {
            driver_id: Some("test.recovery".into()),
            ..Default::default()
        };
        let required = BTreeSet::new();
        let handle = match mode {
            0 => Handle::Sync(registry.open(
                &candidate,
                &selection,
                &required,
                ExecutionMode::Sync,
                ConnectionOwnership::Owned,
            )?),
            1 => Handle::Native(
                registry
                    .open_native(
                        &candidate,
                        &selection,
                        &required,
                        ConnectionOwnership::Owned,
                    )
                    .await?,
            ),
            _ => Handle::Worker(
                registry
                    .open_worker(
                        &candidate,
                        &selection,
                        &required,
                        ConnectionOwnership::Owned,
                    )
                    .await?,
            ),
        };
        assert_eq!(
            handle
                .invoke(CatalogRequest::SwitchOpenAll)
                .await
                .unwrap_err()
                .kind,
            ErrorKind::Transport
        );
        assert!(bus.needs_recovery(&key, address)?);
        assert_eq!(
            handle
                .invoke(CatalogRequest::SwitchOpenAll)
                .await
                .unwrap_err()
                .kind,
            ErrorKind::SessionNeedsRecovery
        );
        assert_eq!(
            handle.recover().await.unwrap_err().kind,
            ErrorKind::SessionNeedsRecovery
        );
        assert!(!state.events.lock().unwrap().iter().any(|e| e == "SDC"));
        handle.invoke(CatalogRequest::DeviceClear).await?;
        assert!(!bus.needs_recovery(&key, address)?);
        handle.invoke(CatalogRequest::SwitchOpenAll).await?;
        state.fail_read.store(true, Ordering::SeqCst);
        handle
            .invoke(CatalogRequest::SwitchOpenAll)
            .await
            .unwrap_err();
        state.fail_clear.store(true, Ordering::SeqCst);
        assert_eq!(
            handle
                .invoke(CatalogRequest::AbortAndReset)
                .await
                .unwrap_err()
                .kind,
            ErrorKind::Transport
        );
        assert!(!state.events.lock().unwrap().iter().any(|e| e == "reset"));
        assert!(bus.needs_recovery(&key, address)?);
        handle.invoke(CatalogRequest::AbortAndReset).await?;
        assert!(!bus.needs_recovery(&key, address)?);
        handle.invoke(CatalogRequest::SwitchOpenAll).await?;
        handle.close().await?;
        assert_eq!(
            state
                .events
                .lock()
                .unwrap()
                .iter()
                .filter(|e| e.as_str() == "close")
                .count(),
            1
        );
    }
    Ok(())
}

#[derive(Clone, Copy)]
enum FalseClear {
    Text,
    Empty,
    Conditional,
    Late,
}
struct FalseRecovery(FalseClear);
impl Engine for FalseRecovery {
    type Check = ();
    fn operations(&self) -> BTreeSet<Operation> {
        [
            CatalogOperation::SwitchOpenAll,
            CatalogOperation::DeviceClear,
            CatalogOperation::AbortAndReset,
        ]
        .into_iter()
        .map(Operation::Catalog)
        .collect()
    }
    fn prepare(&self, r: &CatalogRequest) -> Result<Vec<Step<()>>> {
        if matches!(r, CatalogRequest::SwitchOpenAll) {
            return Ok(vec![Step::Query("fail".into(), ())]);
        }
        Ok(match self.0 {
            FalseClear::Text => vec![Step::Write("*CLS".into())],
            FalseClear::Empty => vec![],
            FalseClear::Conditional => vec![Step::When {
                condition: (),
                step: Box::new(Step::DeviceClear),
            }],
            FalseClear::Late => vec![Step::Write("reset".into()), Step::DeviceClear],
        })
    }
    fn should_run(&self, _: &()) -> Result<bool> {
        Ok(false)
    }
    fn decode(&self, _: (), _: &str) -> Result<Option<CatalogReply>> {
        Ok(None)
    }
}
#[tokio::test]
async fn false_or_skippable_procedural_clear_never_recovers_uncoordinated_io() -> Result<()> {
    for plan in [
        FalseClear::Text,
        FalseClear::Empty,
        FalseClear::Conditional,
        FalseClear::Late,
    ] {
        for request in [CatalogRequest::DeviceClear, CatalogRequest::AbortAndReset] {
            let state = Arc::new(State::default());
            state.fail_read.store(true, Ordering::SeqCst);
            let mut d = procedural::Device::new(
                FalseRecovery(plan),
                Box::new(Io(state.clone())),
                ConnectionOwnership::Owned,
            );
            assert_eq!(
                d.invoke(CatalogRequest::SwitchOpenAll).unwrap_err().kind,
                ErrorKind::Transport
            );
            assert_eq!(
                d.invoke(request.clone()).unwrap_err().kind,
                ErrorKind::DriverContractViolation
            );
            assert_eq!(
                d.invoke(CatalogRequest::SwitchOpenAll).unwrap_err().kind,
                ErrorKind::SessionNeedsRecovery
            );
            d.close()?;
            assert_eq!(*state.events.lock().unwrap(), vec!["fail", "close"]);
            let state = Arc::new(State::default());
            state.fail_read.store(true, Ordering::SeqCst);
            let mut d = procedural::AsyncDevice::new(
                FalseRecovery(plan),
                Box::new(Io(state.clone())),
                ConnectionOwnership::Owned,
            );
            assert_eq!(
                d.invoke_async(CatalogRequest::SwitchOpenAll)
                    .await
                    .unwrap_err()
                    .kind,
                ErrorKind::Transport
            );
            assert_eq!(
                d.invoke_async(request).await.unwrap_err().kind,
                ErrorKind::DriverContractViolation
            );
            assert_eq!(
                d.invoke_async(CatalogRequest::SwitchOpenAll)
                    .await
                    .unwrap_err()
                    .kind,
                ErrorKind::SessionNeedsRecovery
            );
            d.close()?;
            assert_eq!(*state.events.lock().unwrap(), vec!["fail", "close"]);
        }
    }
    Ok(())
}
