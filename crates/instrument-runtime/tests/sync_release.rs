use instrument_api::{
    catalog::{CatalogExecutor, CatalogRequest},
    *,
};
use instrument_runtime::*;
use std::{
    collections::BTreeSet,
    sync::{
        atomic::{AtomicUsize, Ordering},
        Arc, Mutex,
    },
};
struct Trace {
    closes: AtomicUsize,
    close_panic: bool,
    close_error: bool,
    drop_panic: bool,
    shutdown_panic: bool,
    owner: Mutex<Option<DeviceHandle>>,
}
struct Backend(Arc<Trace>);
impl SafeShutdown for Backend {
    fn shutdown(&mut self) -> Result<()> {
        assert!(!self.0.shutdown_panic, "injected shutdown panic");
        Ok(())
    }
}
impl DeviceBackend for Backend {
    fn operations(&self) -> BTreeSet<Operation> {
        [Operation::Shutdown].into_iter().collect()
    }
    fn shutdown(&mut self) -> Option<&mut dyn SafeShutdown> {
        Some(self)
    }
    fn close(&mut self) -> Result<()> {
        self.0.closes.fetch_add(1, Ordering::SeqCst);
        let owner = self.0.owner.lock().unwrap().clone();
        if let Some(owner) = owner {
            assert_eq!(
                owner.close(false).unwrap_err().kind,
                ErrorKind::DriverContractViolation
            );
            assert_eq!(
                owner
                    .invoke(CatalogRequest::SwitchOpenAll)
                    .unwrap_err()
                    .kind,
                ErrorKind::DriverContractViolation
            );
        }
        assert!(!self.0.close_panic, "injected resource close panic");
        if self.0.close_error {
            Err(DriverError::new(
                ErrorKind::Transport,
                "original release error",
            ))
        } else {
            Ok(())
        }
    }
}
impl Drop for Backend {
    fn drop(&mut self) {
        assert!(!self.0.drop_panic, "injected resource destructor panic");
    }
}
struct Factory(Arc<Trace>);
impl DriverFactory for Factory {
    fn descriptor(&self) -> DriverDescriptor {
        DriverDescriptor {
            id: "test.sync-release".into(),
            contract_major: CONTRACT_MAJOR,
            rules: vec![MatchRule::ExactIdentity {
                scheme: "test".into(),
                manufacturer: "Example".into(),
                model: "RELEASE".into(),
            }],
            operations: [Operation::Shutdown].into_iter().collect(),
        }
    }
    fn open(&self, _: &OpenContext<'_>) -> Result<Box<dyn DeviceBackend>> {
        Ok(Box::new(Backend(self.0.clone())))
    }
}
fn fixture(
    close_panic: bool,
    close_error: bool,
    drop_panic: bool,
    shutdown_panic: bool,
) -> (DeviceHandle, Arc<Trace>) {
    let trace = Arc::new(Trace {
        closes: AtomicUsize::new(0),
        close_panic,
        close_error,
        drop_panic,
        shutdown_panic,
        owner: Mutex::new(None),
    });
    let registry =
        DriverRegistry::new([Arc::new(Factory(trace.clone())) as Arc<dyn DriverFactory>]).unwrap();
    let candidate = Candidate {
        endpoint: Endpoint {
            scheme: "test".into(),
            address: "release".into(),
        },
        identity: Identity::default(),
    };
    let selection = Selection {
        driver_id: Some("test.sync-release".into()),
        ..Default::default()
    };
    (
        registry
            .open(
                &candidate,
                &selection,
                &BTreeSet::new(),
                ExecutionMode::Sync,
                ConnectionOwnership::Owned,
            )
            .unwrap(),
        trace,
    )
}
#[test]
fn close_and_destruction_failures_are_independent_and_replayed_once() {
    for (panic, error) in [(true, false), (false, true)] {
        let (handle, trace) = fixture(panic, error, true, false);
        let first = handle.close(false).unwrap_err();
        assert!(first.message.contains("resource destruction panicked"));
        assert!(first.message.contains(if panic {
            "resource close panicked"
        } else {
            "original release error"
        }));
        assert_eq!(first, handle.close(false).unwrap_err());
        let proof = handle.resource_release_snapshot();
        assert!(proof.attempt_started);
        assert!(proof.resource_terminal);
        assert!(proof.release_result.unwrap().is_err());
        assert_eq!(trace.closes.load(Ordering::SeqCst), 1);
    }
}
#[test]
fn shutdown_panic_still_releases_and_records_distinct_resource_success() {
    let (handle, trace) = fixture(false, false, false, true);
    assert!(handle
        .close(true)
        .unwrap_err()
        .message
        .contains("protocol shutdown panicked"));
    assert_eq!(trace.closes.load(Ordering::SeqCst), 1);
    let proof = handle.resource_release_snapshot();
    assert!(proof.resource_terminal);
    assert!(proof.release_result.unwrap().is_ok());
}
#[test]
fn canceled_invocation_scope_cannot_skip_resource_close_and_reentry_stays_local() {
    let (handle, trace) = fixture(false, false, false, false);
    *trace.owner.lock().unwrap() = Some(handle.clone());
    let cancel = instrument_api::cancellation::CancellationFlag::default();
    cancel.cancel();
    let _scope = cancel.enter();
    handle.request_close(false);
    handle.close(false).unwrap();
    assert_eq!(trace.closes.load(Ordering::SeqCst), 1);
    trace.owner.lock().unwrap().take();
}
struct Holder(DeviceHandle);
impl Drop for Holder {
    fn drop(&mut self) {
        self.0.close(false).unwrap();
    }
}
thread_local! { static HOLDER:std::cell::RefCell<Option<Holder>>=const { std::cell::RefCell::new(None) }; }
#[test]
fn explicit_release_from_tls_destructor_has_no_guard_destructor_dependency() {
    let (handle, trace) = fixture(false, false, false, false);
    let owned = handle.clone();
    std::thread::spawn(move || {
        HOLDER.with(|holder| *holder.borrow_mut() = Some(Holder(owned.clone())));
        // Initializes the historical TLS guard after HOLDER on an ordinary call.
        let _ = owned.invoke(CatalogRequest::SwitchOpenAll);
    })
    .join()
    .unwrap();
    assert_eq!(trace.closes.load(Ordering::SeqCst), 1);
    assert!(handle
        .resource_release_snapshot()
        .release_result
        .unwrap()
        .is_ok());
}
