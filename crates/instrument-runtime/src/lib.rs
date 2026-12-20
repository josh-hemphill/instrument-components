//! Explicit registration and capability views; native and worker async are optional.
//! This crate does not depend on the legacy core, SCPI, VISA, or any device package.
use instrument_api::catalog::{CatalogExecutor, CatalogReply, CatalogRequest};
use instrument_api::*;
use std::collections::{BTreeMap, BTreeSet};
use std::sync::{
    atomic::{AtomicBool, AtomicU8, AtomicUsize, Ordering},
    Arc, Mutex, MutexGuard,
};

#[cfg(feature = "async")]
mod attachment;
#[cfg(feature = "async")]
pub use attachment::{
    CatalogInvocationAttachment, CatalogInvocationFence, CatalogInvocationFrame,
    CatalogInvocationRegistrar,
};
mod deadline;
mod invocation;
mod timing;
pub use deadline::{InvocationAdmission, InvocationClock, InvocationDeadline};
pub use timing::whole_readiness_milliseconds;
/// Per-caller metadata wait edge; dropping it does not request or cancel close.
pub struct CloseJoinGuard {
    _wait: invocation::Wait,
}
mod release;
#[cfg(feature = "async")]
use release::discard_panic;
use release::{catch_provider_panic, release_backend};
/// Actual host resource release, independent of protocol shutdown or electrical
/// safety. Failed release is terminal with unknown release, never success.
#[derive(Clone, Debug)]
pub struct ResourceReleaseSnapshot {
    pub attempt_started: bool,
    pub resource_terminal: bool,
    pub release_result: Option<Result<()>>,
    pub interrupted: bool,
}
#[derive(Default)]
struct BackendReleaseState {
    started: bool,
    interrupted: bool,
    result: Option<Result<()>>,
}
impl BackendReleaseState {
    fn snapshot(&self) -> ResourceReleaseSnapshot {
        ResourceReleaseSnapshot {
            attempt_started: self.started,
            resource_terminal: self.result.is_some(),
            release_result: self.result.clone(),
            interrupted: self.interrupted,
        }
    }
}
fn shutdown_supported(operations: &BTreeSet<Operation>) -> bool {
    operations.contains(&Operation::Shutdown)
        || operations.contains(&Operation::Catalog(
            instrument_api::catalog::CatalogOperation::Shutdown,
        ))
}
fn error(kind: ErrorKind, message: impl Into<String>) -> DriverError {
    DriverError::new(kind, message)
}
// Per-session thread evidence has no destructor-order dependency on TLS.
struct Active<'a> {
    thread: &'a Mutex<Option<std::thread::ThreadId>>,
    _context: invocation::Execution,
}
impl<'a> Active<'a> {
    fn check(
        owner: &Mutex<Option<std::thread::ThreadId>>,
        identity: &invocation::Owner,
    ) -> Result<()> {
        invocation::reject(identity)?;
        if *owner.lock().unwrap_or_else(|p| p.into_inner()) == Some(std::thread::current().id()) {
            Err(error(
                ErrorKind::DriverContractViolation,
                "backend must not reenter its device handle",
            ))
        } else {
            Ok(())
        }
    }
    fn enter(
        owner: &'a Mutex<Option<std::thread::ThreadId>>,
        identity: &invocation::Owner,
    ) -> Self {
        *owner.lock().unwrap_or_else(|p| p.into_inner()) = Some(std::thread::current().id());
        Self {
            thread: owner,
            _context: invocation::enter(identity),
        }
    }
}
impl Drop for Active<'_> {
    fn drop(&mut self) {
        *self.thread.lock().unwrap_or_else(|p| p.into_inner()) = None;
    }
}

fn measurement(value: Measurement) -> Result<Measurement> {
    if value.status == MeasurementStatus::Valid && !value.value.is_finite() {
        Err(error(
            ErrorKind::DriverContractViolation,
            "valid measurement must be finite",
        ))
    } else {
        Ok(value)
    }
}
fn same(a: &str, b: &str) -> bool {
    a.trim().eq_ignore_ascii_case(b.trim())
}

// The single '*' wildcard is a shared contract; no regex engine/culture dependency.
fn pattern(pattern: &str, value: &str) -> bool {
    let p = pattern.trim().to_ascii_lowercase();
    let v = value.trim().to_ascii_lowercase();
    let (mut pi, mut vi, mut star, mut retry) = (0, 0, None, 0);
    let (p, v) = (p.as_bytes(), v.as_bytes());
    while vi < v.len() {
        if pi < p.len() && p[pi] != b'*' && p[pi] == v[vi] {
            pi += 1;
            vi += 1;
        } else if pi < p.len() && p[pi] == b'*' {
            star = Some(pi);
            pi += 1;
            retry = vi;
        } else if let Some(s) = star {
            retry += 1;
            vi = retry;
            pi = s + 1;
        } else {
            return false;
        }
    }
    while pi < p.len() && p[pi] == b'*' {
        pi += 1;
    }
    pi == p.len()
}

fn rank(rule: &MatchRule, c: &Candidate, standard_scpi: bool) -> Option<u8> {
    match rule {
        MatchRule::ExactIdentity {
            scheme,
            manufacturer,
            model,
        } if same(scheme, &c.endpoint.scheme)
            && c.identity
                .manufacturer
                .as_deref()
                .map(|v| same(manufacturer, v))
                == Some(true)
            && c.identity.model.as_deref().map(|v| same(model, v)) == Some(true) =>
        {
            Some(3)
        }
        MatchRule::ExactProduct {
            scheme,
            vendor_id,
            product_id,
        } if same(scheme, &c.endpoint.scheme)
            && c.identity.vendor_id == Some(*vendor_id)
            && c.identity.product_id == Some(*product_id) =>
        {
            Some(3)
        }
        MatchRule::Family {
            scheme,
            manufacturer,
            model_pattern,
        } if same(scheme, &c.endpoint.scheme)
            && c.identity
                .manufacturer
                .as_deref()
                .map(|v| same(manufacturer, v))
                == Some(true)
            && c.identity
                .model
                .as_deref()
                .map(|v| pattern(model_pattern, v))
                == Some(true) =>
        {
            Some(2)
        }
        MatchRule::StandardScpi { scheme } if standard_scpi && same(scheme, &c.endpoint.scheme) => {
            Some(1)
        }
        _ => None,
    }
}

#[derive(Debug, Clone, Default)]
pub struct Selection {
    pub driver_id: Option<String>,
    pub preferences: BTreeMap<String, i32>,
    pub allow_standard_scpi: bool,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct MatchEvidence {
    pub driver_id: String,
    pub preference: i32,
    pub rank: u8,
    pub explicit: bool,
}

/// Passive frozen registration envelope, not proof of endpoint/provider support.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct RegistrationSnapshot {
    pub evidence: MatchEvidence,
    pub operations: BTreeSet<Operation>,
    pub execution_modes: BTreeSet<ExecutionMode>,
}

struct Registration {
    descriptor: DriverDescriptor,
    factory: Arc<dyn DriverFactory>,
    modes: BTreeSet<ExecutionMode>,
}

/// Frozen registry; applications construct one with statically referenced factories.
pub struct DriverRegistry {
    registrations: BTreeMap<String, Registration>,
}

impl DriverRegistry {
    pub fn new(factories: impl IntoIterator<Item = Arc<dyn DriverFactory>>) -> Result<Self> {
        #[cfg(feature = "async")]
        let _shadow = attachment::AmbientScope::shadow();
        let mut registrations = BTreeMap::new();
        for factory in factories {
            let descriptor = factory.descriptor();
            if descriptor.contract_major != CONTRACT_MAJOR {
                return Err(error(ErrorKind::IncompatibleContract, &descriptor.id));
            }
            if descriptor.id.trim() != descriptor.id
                || !descriptor.id.contains('.')
                || !descriptor
                    .id
                    .as_bytes()
                    .first()
                    .map(|b| b.is_ascii_lowercase())
                    .unwrap_or(false)
                || descriptor.id.split('.').any(str::is_empty)
                || descriptor
                    .id
                    .bytes()
                    .any(|b| !(b.is_ascii_lowercase() || b.is_ascii_digit() || b"._-".contains(&b)))
                || descriptor.rules.is_empty()
            {
                return Err(error(
                    ErrorKind::InvalidArgument,
                    "driver needs a namespaced lowercase ID and matching rules",
                ));
            }
            for rule in &descriptor.rules {
                let invalid = match rule {
                    MatchRule::ExactIdentity {
                        scheme,
                        manufacturer,
                        model,
                    } => {
                        scheme.trim().is_empty()
                            || manufacturer.trim().is_empty()
                            || model.trim().is_empty()
                    }
                    MatchRule::ExactProduct { scheme, .. } | MatchRule::StandardScpi { scheme } => {
                        scheme.trim().is_empty()
                    }
                    MatchRule::Family {
                        scheme,
                        manufacturer,
                        model_pattern,
                    } => {
                        scheme.trim().is_empty()
                            || manufacturer.trim().is_empty()
                            || manufacturer.contains('*')
                            || model_pattern.trim().is_empty()
                    }
                };
                if invalid {
                    return Err(error(ErrorKind::InvalidArgument, "invalid matching rule"));
                }
            }
            let modes = factory.execution_modes();
            if modes.is_empty() {
                return Err(error(
                    ErrorKind::InvalidArgument,
                    "driver must declare an execution mode",
                ));
            }
            let id = descriptor.id.clone();
            if registrations
                .insert(
                    id.clone(),
                    Registration {
                        descriptor,
                        factory,
                        modes,
                    },
                )
                .is_some()
            {
                return Err(error(ErrorKind::DuplicateDriver, id));
            }
        }
        Ok(Self { registrations })
    }

    pub fn select(&self, candidate: &Candidate, selection: &Selection) -> Result<MatchEvidence> {
        if candidate.endpoint.scheme.trim().is_empty()
            || candidate.endpoint.address.trim().is_empty()
        {
            return Err(error(
                ErrorKind::InvalidArgument,
                "endpoint scheme/address required",
            ));
        }
        if let Some(id) = &selection.driver_id {
            let registration = self
                .registrations
                .get(id)
                .ok_or_else(|| error(ErrorKind::DriverNotFound, id))?;
            // An explicit binding overrides identity hints, but not endpoint schemes.
            let compatible = registration.descriptor.rules.iter().any(|r| match r {
                MatchRule::ExactIdentity { scheme, .. }
                | MatchRule::ExactProduct { scheme, .. }
                | MatchRule::Family { scheme, .. }
                | MatchRule::StandardScpi { scheme } => same(scheme, &candidate.endpoint.scheme),
            });
            if !compatible {
                return Err(error(
                    ErrorKind::DriverNotFound,
                    "explicit driver does not support endpoint scheme",
                ));
            }
            return Ok(MatchEvidence {
                driver_id: id.clone(),
                preference: 0,
                rank: 0,
                explicit: true,
            });
        }
        let mut matches = Vec::new();
        for (id, registration) in &self.registrations {
            if let Some(rank) = registration
                .descriptor
                .rules
                .iter()
                .filter_map(|r| rank(r, candidate, selection.allow_standard_scpi))
                .max()
            {
                matches.push(MatchEvidence {
                    driver_id: id.clone(),
                    preference: *selection.preferences.get(id).unwrap_or(&0),
                    rank,
                    explicit: false,
                });
            }
        }
        matches.sort_by(|a, b| {
            (b.preference, b.rank)
                .cmp(&(a.preference, a.rank))
                .then_with(|| a.driver_id.cmp(&b.driver_id))
        });
        let first = matches
            .first()
            .ok_or_else(|| error(ErrorKind::DriverNotFound, "no eligible driver"))?;
        let tied: Vec<_> = matches
            .iter()
            .filter(|m| (m.preference, m.rank) == (first.preference, first.rank))
            .map(|m| m.driver_id.as_str())
            .collect();
        if tied.len() > 1 {
            return Err(error(ErrorKind::AmbiguousDriver, tied.join(", ")));
        }
        Ok(first.clone())
    }

    /// Select a frozen registration envelope without opening or probing a device.
    pub fn inspect(
        &self,
        candidate: &Candidate,
        selection: &Selection,
    ) -> Result<RegistrationSnapshot> {
        let evidence = self.select(candidate, selection)?;
        let registration = &self.registrations[&evidence.driver_id];
        Ok(RegistrationSnapshot {
            evidence,
            operations: registration.descriptor.operations.clone(),
            execution_modes: registration.modes.clone(),
        })
    }

    /// Selection/passive discovery never opens or probes the endpoint.
    pub fn open(
        &self,
        candidate: &Candidate,
        selection: &Selection,
        required: &BTreeSet<Operation>,
        mode: ExecutionMode,
        ownership: ConnectionOwnership,
    ) -> Result<DeviceHandle> {
        #[cfg(feature = "async")]
        let _shadow = attachment::AmbientScope::shadow();
        if mode != ExecutionMode::Sync {
            return Err(error(
                ErrorKind::UnsupportedExecutionMode,
                "direct sync Open requires Sync; use open_native or open_worker for async",
            ));
        }
        let evidence = self.select(candidate, selection)?;
        let registration = &self.registrations[&evidence.driver_id];
        if !registration.modes.contains(&ExecutionMode::Sync) {
            return Err(error(
                ErrorKind::UnsupportedExecutionMode,
                "driver does not support direct sync execution",
            ));
        }
        if !required.is_subset(&registration.descriptor.operations) {
            return Err(error(
                ErrorKind::UnsupportedOperation,
                "required operation outside driver support envelope",
            ));
        }
        let mut backend = catch_provider_panic(
            || {
                registration.factory.open(&OpenContext {
                    candidate,
                    ownership,
                    required,
                })
            },
            "provider factory open panicked",
        )
        .and_then(|value| value)?;
        let validation = catch_provider_panic(
            || {
                let operations = backend.operations();
                let invalid = operations
                    .iter()
                    .any(|o| matches!(o, Operation::Catalog(_)))
                    && backend.catalog().is_none()
                    || !operations.is_subset(&registration.descriptor.operations)
                    || (operations.contains(&Operation::MeasureVoltageDc)
                        && backend.dmm().is_none())
                    || ([
                        Operation::SetVoltage,
                        Operation::ReadVoltage,
                        Operation::OutputEnable,
                    ]
                    .iter()
                    .any(|o| operations.contains(o))
                        && backend.psu().is_none())
                    || (operations.contains(&Operation::RemoteSense)
                        && backend.remote_sense().is_none())
                    || (operations.contains(&Operation::Reset) && backend.reset().is_none())
                    || (operations.contains(&Operation::Shutdown) && backend.shutdown().is_none());
                if invalid || !required.is_subset(&operations) {
                    Err(error(
                        if invalid {
                            ErrorKind::DriverContractViolation
                        } else {
                            ErrorKind::UnsupportedOperation
                        },
                        "invalid/insufficient opened capabilities",
                    ))
                } else {
                    Ok(operations)
                }
            },
            "provider capability validation panicked",
        )
        .and_then(|value| value);
        let operations = match validation {
            Ok(operations) => operations,
            Err(mut failure) => {
                if let Err(cleanup) = release_backend(backend, |backend| backend.close()) {
                    failure.message.push_str(&format!("; cleanup: {cleanup}"));
                }
                return Err(failure);
            }
        };
        Ok(DeviceHandle {
            inner: Arc::new(Inner {
                owner: invocation::Owner::default(),
                close_result: Mutex::new(None),
                active_thread: Mutex::new(None),
                release: Mutex::new(BackendReleaseState::default()),
                close_request: AtomicU8::new(0),
                closed: AtomicBool::new(false),
                waiting: AtomicUsize::new(0),
                session: Mutex::new(Session {
                    backend: Some(backend),
                    needs_recovery: false,
                    close_outcome: None,
                }),
                operations,
                evidence,
            }),
        })
    }
}

struct Session {
    backend: Option<Box<dyn DeviceBackend>>,
    needs_recovery: bool,
    close_outcome: Option<(bool, Result<()>)>,
}
struct Inner {
    close_result: Mutex<Option<Result<()>>>,
    owner: invocation::Owner,
    active_thread: Mutex<Option<std::thread::ThreadId>>,
    release: Mutex<BackendReleaseState>,
    close_request: AtomicU8, // 0 open; 1 resource-only close; 2 shutdown close.
    closed: AtomicBool,
    waiting: AtomicUsize,
    session: Mutex<Session>,
    operations: BTreeSet<Operation>,
    evidence: MatchEvidence,
}
impl Drop for Inner {
    fn drop(&mut self) {
        // Resource release only, never implicit reset/output commands on Drop.
        let _context = invocation::enter(&self.owner);
        let session = self.session.get_mut().unwrap_or_else(|p| p.into_inner());
        if let Some(backend) = session.backend.take() {
            self.release
                .get_mut()
                .unwrap_or_else(|p| p.into_inner())
                .started = true;
            let result = release_backend(backend, |backend| backend.close());
            self.release
                .get_mut()
                .unwrap_or_else(|p| p.into_inner())
                .result = Some(result);
        }
    }
}

/// Cheaply cloned typed views share one connection and whole-operation lock.
#[derive(Clone)]
pub struct DeviceHandle {
    inner: Arc<Inner>,
}

impl DeviceHandle {
    /// Validate and register this caller before any facade close fence changes.
    pub fn begin_close_join(&self) -> Result<CloseJoinGuard> {
        Active::check(&self.inner.active_thread, &self.inner.owner)?;
        Ok(CloseJoinGuard {
            _wait: invocation::begin_wait(&self.inner.owner)?,
        })
    }
    /// True as soon as close rejects new/queued work, including after close completes.
    pub fn closing_requested(&self) -> bool {
        self.inner.close_request.load(Ordering::Acquire) != 0
    }
    /// Requests waiting for the connection gate, including recovery and close.
    pub fn pending_operations(&self) -> usize {
        self.inner.waiting.load(Ordering::Acquire)
    }
    pub fn evidence(&self) -> &MatchEvidence {
        &self.inner.evidence
    }
    pub fn operations(&self) -> &BTreeSet<Operation> {
        &self.inner.operations
    }
    pub fn close_outcome_snapshot(&self) -> Option<Result<()>> {
        self.inner
            .close_result
            .lock()
            .unwrap_or_else(|p| p.into_inner())
            .clone()
    }
    pub fn resource_release_snapshot(&self) -> ResourceReleaseSnapshot {
        self.inner
            .release
            .lock()
            .unwrap_or_else(|p| p.into_inner())
            .snapshot()
    }
    /// Nonwaiting fence. Close performs actual joining and resource release.
    pub fn request_close(&self, require_shutdown: bool) {
        let _ = self.inner.close_request.compare_exchange(
            0,
            if require_shutdown { 2 } else { 1 },
            Ordering::AcqRel,
            Ordering::Acquire,
        );
    }
    fn lifecycle(&self) -> Result<()> {
        Active::check(&self.inner.active_thread, &self.inner.owner)?;
        if self.inner.closed.load(Ordering::Acquire) {
            return Err(error(ErrorKind::SessionClosed, "session closed"));
        }
        if self.inner.close_request.load(Ordering::Acquire) != 0 {
            return Err(error(ErrorKind::SessionClosing, "close requested"));
        }
        Ok(())
    }
    fn lock(&self) -> Result<MutexGuard<'_, Session>> {
        self.inner.waiting.fetch_add(1, Ordering::AcqRel);
        let acquired = loop {
            if let Err(e) = instrument_api::cancellation::check(false) {
                self.inner.waiting.fetch_sub(1, Ordering::AcqRel);
                return Err(e);
            }
            match self.inner.session.try_lock() {
                Ok(guard) => break Ok(guard),
                Err(std::sync::TryLockError::Poisoned(e)) => break Err(e),
                Err(std::sync::TryLockError::WouldBlock) => {
                    std::thread::sleep(std::time::Duration::from_millis(2))
                }
            }
        };
        self.inner.waiting.fetch_sub(1, Ordering::AcqRel);
        acquired.map_err(|_| {
            error(
                ErrorKind::DriverContractViolation,
                "provider panicked; session poisoned",
            )
        })
    }
    fn run<T>(
        &self,
        operation: Operation,
        f: impl FnOnce(&mut dyn DeviceBackend) -> Result<T>,
    ) -> Result<T> {
        self.run_with_admission(operation, f, |_| true)
    }
    fn run_with_admission<T>(
        &self,
        operation: Operation,
        f: impl FnOnce(&mut dyn DeviceBackend) -> Result<T>,
        dispatched: impl FnOnce(&T) -> bool,
    ) -> Result<T> {
        #[cfg(feature = "async")]
        let _shadow = attachment::AmbientScope::shadow();
        self.lifecycle()?;
        let _wait = invocation::begin_wait(&self.inner.owner)?;
        let mut session = self.lock()?;
        if session.backend.is_none() {
            return Err(error(ErrorKind::SessionClosed, "session closed"));
        }
        if self.inner.close_request.load(Ordering::Acquire) != 0 {
            return Err(error(ErrorKind::SessionClosing, "close requested"));
        }
        if session.needs_recovery && !explicit_recovery(operation) {
            return Err(error(
                ErrorKind::SessionNeedsRecovery,
                "provider recovery required",
            ));
        }
        if !self.inner.operations.contains(&operation) {
            return Err(error(
                ErrorKind::UnsupportedOperation,
                format!("{operation:?}"),
            ));
        }
        let _active = Active::enter(&self.inner.active_thread, &self.inner.owner);
        let result = catch_provider_panic(
            || f(session.backend.as_deref_mut().unwrap()),
            "provider invocation panicked",
        )
        .and_then(|value| value);
        // An admission refusal is terminal. A concurrent stop cannot turn it
        // into a cancellation after dispatch or require provider recovery.
        match &result {
            Ok(value) if !dispatched(value) => return result,
            Err(e) if e.kind == ErrorKind::CancelledBeforeDispatch => return result,
            _ => {}
        }
        let result = instrument_api::cancellation::check(true).and(result);
        if result.is_ok() && explicit_recovery(operation) {
            session.needs_recovery = false;
        }
        if let Err(e) = &result {
            if !matches!(
                e.kind,
                ErrorKind::InvalidArgument
                    | ErrorKind::UnsupportedOperation
                    | ErrorKind::CancelledBeforeDispatch
            ) {
                session.needs_recovery = true;
            }
        }
        result
    }
    pub fn dmm(&self) -> Dmm {
        Dmm(self.clone())
    }
    pub fn psu(&self) -> PowerSupply {
        PowerSupply(self.clone())
    }
    pub fn reset(&self) -> Result<()> {
        self.run(Operation::Reset, |b| {
            b.reset()
                .ok_or_else(|| error(ErrorKind::DriverContractViolation, "reset accessor removed"))?
                .reset()
        })
    }
    pub fn set_sense_mode(&self, channel: u32, mode: SenseMode) -> Result<()> {
        channel_valid(channel)?;
        self.run(Operation::RemoteSense, |b| {
            b.remote_sense()
                .ok_or_else(|| error(ErrorKind::DriverContractViolation, "sense accessor removed"))?
                .set_mode(channel, mode)
        })
    }
    pub fn recover(&self) -> Result<()> {
        #[cfg(feature = "async")]
        let _shadow = attachment::AmbientScope::shadow();
        self.lifecycle()?;
        let _wait = invocation::begin_wait(&self.inner.owner)?;
        let mut session = self.lock()?;
        if self.inner.close_request.load(Ordering::Acquire) != 0 {
            return Err(error(ErrorKind::SessionClosing, "close requested"));
        }
        if !session.needs_recovery {
            return Ok(());
        }
        let _active = Active::enter(&self.inner.active_thread, &self.inner.owner);
        let backend = session
            .backend
            .as_deref_mut()
            .ok_or_else(|| error(ErrorKind::SessionClosed, "closed"))?;
        catch_provider_panic(|| backend.recover(), "provider recovery panicked")
            .and_then(|value| value)?;
        instrument_api::cancellation::check(true)?;
        session.needs_recovery = false;
        Ok(())
    }
    /// Rejects queued work, waits for active operations, optionally shuts down, and
    /// always closes resources even if shutdown fails. Repeated checked close replays
    /// the first outcome and cannot strengthen a resource-only close into shutdown.
    pub fn close(&self, require_shutdown: bool) -> Result<()> {
        #[cfg(feature = "async")]
        let _shadow = attachment::AmbientScope::shadow();
        let _close_cancellation = instrument_api::cancellation::Scope::enter(Arc::new(|| false));
        Active::check(&self.inner.active_thread, &self.inner.owner)?;
        let _wait = invocation::begin_wait(&self.inner.owner)?;
        let requested = if require_shutdown { 2 } else { 1 };
        let first = match self.inner.close_request.compare_exchange(
            0,
            requested,
            Ordering::AcqRel,
            Ordering::Acquire,
        ) {
            Ok(_) => requested,
            Err(first) => first,
        };
        let shutdown_requested = first == 2;
        let mut session = self.lock()?;
        let Some(mut backend) = session.backend.take() else {
            return match &session.close_outcome {
                Some((_, Err(failure))) => Err(failure.clone()),
                Some((shutdown, _)) if require_shutdown && !*shutdown => Err(error(
                    ErrorKind::Shutdown,
                    "cannot strengthen the first close request",
                )),
                Some((_, outcome)) => outcome.clone(),
                None => Err(error(
                    ErrorKind::DriverContractViolation,
                    "missing close outcome",
                )),
            };
        };
        let _active = Active::enter(&self.inner.active_thread, &self.inner.owner);
        let mut failures = Vec::new();
        let protocol = catch_provider_panic(
            || {
                if shutdown_requested && !shutdown_supported(&self.inner.operations) {
                    failures.push("safe shutdown is not enabled for this session".into());
                } else if shutdown_requested {
                    let recovered = if session.needs_recovery {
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
                        if !self.inner.operations.contains(&Operation::Shutdown) {
                            match backend
                                .catalog()
                                .ok_or_else(|| {
                                    error(
                                        ErrorKind::DriverContractViolation,
                                        "shutdown catalog removed",
                                    )
                                })
                                .and_then(|b| b.invoke(CatalogRequest::Shutdown))
                                .and_then(|r| r.into_unit())
                            {
                                Ok(()) => (),
                                Err(e) => failures.push(e.to_string()),
                            }
                        } else {
                            match backend.shutdown() {
                                Some(shutdown) => {
                                    if let Err(e) = shutdown.shutdown() {
                                        failures.push(e.to_string());
                                    }
                                }
                                None => failures.push("safe shutdown unsupported".into()),
                            }
                        }
                    }
                }
            },
            "protocol shutdown panicked",
        );
        if let Err(failure) = protocol {
            failures.push(failure.to_string());
        }
        self.inner
            .release
            .lock()
            .unwrap_or_else(|p| p.into_inner())
            .started = true;
        let released = release_backend(backend, |backend| backend.close());
        self.inner
            .release
            .lock()
            .unwrap_or_else(|p| p.into_inner())
            .result = Some(released.clone());
        if let Err(failure) = released {
            failures.push(failure.to_string());
        }
        let outcome = if failures.is_empty() {
            Ok(())
        } else {
            Err(error(ErrorKind::Shutdown, failures.join("; ")))
        };
        session.close_outcome = Some((shutdown_requested, outcome.clone()));
        *self
            .inner
            .close_result
            .lock()
            .unwrap_or_else(|p| p.into_inner()) = Some(outcome.clone());
        self.inner.closed.store(true, Ordering::Release);
        if outcome.is_err() {
            outcome
        } else if require_shutdown && !shutdown_requested {
            Err(error(
                ErrorKind::Shutdown,
                "cannot strengthen the first close request",
            ))
        } else {
            outcome
        }
    }
}

fn channel_valid(channel: u32) -> Result<()> {
    if channel == 0 {
        Err(error(
            ErrorKind::InvalidArgument,
            "channel must be positive",
        ))
    } else {
        Ok(())
    }
}

pub struct Dmm(DeviceHandle);
impl Dmm {
    pub fn measure_voltage_dc(&self, range: Option<f64>) -> Result<Measurement> {
        if range.map(|r| !r.is_finite() || r <= 0.0).unwrap_or(false) {
            return Err(error(
                ErrorKind::InvalidArgument,
                "range must be finite and positive",
            ));
        }
        self.0.run(Operation::MeasureVoltageDc, |b| {
            measurement(
                b.dmm()
                    .ok_or_else(|| {
                        error(ErrorKind::DriverContractViolation, "DMM accessor removed")
                    })?
                    .measure_voltage_dc(range)?,
            )
        })
    }
}

pub struct PowerSupply(DeviceHandle);
impl PowerSupply {
    pub fn set_voltage(&self, channel: u32, volts: f64) -> Result<()> {
        channel_valid(channel)?;
        if !volts.is_finite() {
            return Err(error(ErrorKind::InvalidArgument, "voltage must be finite"));
        }
        self.0.run(Operation::SetVoltage, |b| {
            b.psu()
                .ok_or_else(|| error(ErrorKind::DriverContractViolation, "PSU accessor removed"))?
                .set_voltage(channel, volts)
        })
    }
    pub fn read_voltage(&self, channel: u32) -> Result<Measurement> {
        channel_valid(channel)?;
        self.0.run(Operation::ReadVoltage, |b| {
            measurement(
                b.psu()
                    .ok_or_else(|| {
                        error(ErrorKind::DriverContractViolation, "PSU accessor removed")
                    })?
                    .read_voltage(channel)?,
            )
        })
    }
    pub fn output_enable(&self, channel: u32, enabled: bool) -> Result<()> {
        channel_valid(channel)?;
        self.0.run(Operation::OutputEnable, |b| {
            b.psu()
                .ok_or_else(|| error(ErrorKind::DriverContractViolation, "PSU accessor removed"))?
                .output_enable(channel, enabled)
        })
    }
}

#[cfg(feature = "async")]
mod asynchronous;
#[cfg(feature = "async")]
pub use asynchronous::*;

impl CatalogExecutor for DeviceHandle {
    fn invoke(&self, request: CatalogRequest) -> Result<CatalogReply> {
        request.validate()?;
        self.run(Operation::Catalog(request.operation()), |b| {
            let reply = b
                .catalog()
                .ok_or_else(|| {
                    error(
                        ErrorKind::DriverContractViolation,
                        "catalog accessor removed",
                    )
                })?
                .invoke(request.clone())?;
            reply.validate(&request)?;
            Ok(reply)
        })
    }
}

pub(crate) fn explicit_recovery(operation: Operation) -> bool {
    matches!(
        operation,
        Operation::Catalog(
            instrument_api::catalog::CatalogOperation::DeviceClear
                | instrument_api::catalog::CatalogOperation::AbortAndReset
        )
    )
}

/// A validated scope reply or proof that the runtime refused the call after
/// catalog lookup. Errors returned by the provider remain ordinary errors.
#[derive(Debug)]
pub enum ScopeDispatch {
    Reply(CatalogReply),
    Expired,
    Cancelled(DriverError),
}
impl ScopeDispatch {
    fn check_request(request: &CatalogRequest) -> Result<()> {
        match request {
            CatalogRequest::OscilloscopePollSingle
            | CatalogRequest::OscilloscopeAbortAcquisition => Ok(()),
            _ => Err(error(
                ErrorKind::InvalidArgument,
                "expected PollSingle or AbortAcquisition",
            )),
        }
    }
    fn into_poll_result(self) -> Result<Option<CatalogReply>> {
        match self {
            Self::Reply(reply) => Ok(Some(reply)),
            Self::Expired => Ok(None),
            Self::Cancelled(error) => Err(error),
        }
    }
}

impl DeviceHandle {
    /// One bounded PollSingle. None proves expiry before the catalog call.
    /// Expiry at admission takes precedence over concurrent cancellation.
    /// Earlier cancellation returns CancelledBeforeDispatch without recovery.
    /// Admission includes handle waiting and capability lookup. An admitted call
    /// always drains and still requires a caller-side reply deadline check.
    pub fn try_poll_single_before(
        &self,
        deadline: InvocationDeadline,
    ) -> Result<Option<CatalogReply>> {
        self.try_scope_before(CatalogRequest::OscilloscopePollSingle, deadline)?
            .into_poll_result()
    }

    /// Admit only PollSingle or AbortAcquisition. Expiry wins over cancellation
    /// at final admission. Earlier cancellation returns CancelledBeforeDispatch.
    /// The caller owns the acquisition and must still check reply time.
    pub fn try_scope_before(
        &self,
        request: CatalogRequest,
        mut deadline: InvocationDeadline,
    ) -> Result<ScopeDispatch> {
        ScopeDispatch::check_request(&request)?;
        self.run_with_admission(
            Operation::Catalog(request.operation()),
            |b| {
                let catalog = b.catalog().ok_or_else(|| {
                    error(
                        ErrorKind::DriverContractViolation,
                        "catalog accessor removed",
                    )
                })?;
                if let Some(refusal) = deadline.scope_refusal(&request)? {
                    return Ok(refusal);
                }
                let reply = catalog.invoke(request.clone())?;
                reply.validate(&request)?;
                Ok(ScopeDispatch::Reply(reply))
            },
            |outcome| matches!(outcome, ScopeDispatch::Reply(_)),
        )
    }

    /// Cancellation is cooperative; a synchronous transfer retains ownership until it drains.
    pub fn invoke_cancellable(
        &self,
        request: CatalogRequest,
        cancellation: &instrument_api::cancellation::CancellationFlag,
    ) -> Result<CatalogReply> {
        let _scope = cancellation.enter();
        instrument_api::cancellation::check(false)?;
        CatalogExecutor::invoke(self, request)
    }
}

#[cfg(test)]
mod cancellation_boundaries {
    use super::*;
    use instrument_api::{cancellation::CancellationFlag, catalog::*};
    use std::sync::{Arc, Condvar, Mutex};
    use std::time::{Duration, Instant};
    #[derive(Default)]
    struct State {
        gate: Mutex<(bool, bool, usize)>,
        wake: Condvar,
    }
    fn ops() -> BTreeSet<Operation> {
        [Operation::Catalog(CatalogOperation::SwitchOpenAll)].into()
    }
    struct Factory(Arc<State>);
    struct Backend(Arc<State>);
    impl DriverFactory for Factory {
        fn descriptor(&self) -> DriverDescriptor {
            DriverDescriptor {
                id: "test.opaque".into(),
                contract_major: CONTRACT_MAJOR,
                rules: vec![MatchRule::ExactIdentity {
                    scheme: "opaque".into(),
                    manufacturer: "Example".into(),
                    model: "Block".into(),
                }],
                operations: ops(),
            }
        }
        fn open(&self, _: &OpenContext<'_>) -> Result<Box<dyn DeviceBackend>> {
            Ok(Box::new(Backend(self.0.clone())))
        }
    }
    impl DeviceBackend for Backend {
        fn operations(&self) -> BTreeSet<Operation> {
            ops()
        }
        fn catalog(&mut self) -> Option<&mut dyn CatalogBackend> {
            Some(self)
        }
        fn close(&mut self) -> Result<()> {
            Ok(())
        }
    }
    impl CatalogBackend for Backend {
        fn invoke(&mut self, _: CatalogRequest) -> Result<CatalogReply> {
            let mut g = self.0.gate.lock().unwrap();
            g.0 = true;
            g.2 += 1;
            self.0.wake.notify_all();
            while !g.1 {
                let (n, t) = self.0.wake.wait_timeout(g, Duration::from_secs(5)).unwrap();
                g = n;
                assert!(!t.timed_out(), "bounded opaque test provider");
            }
            Ok(CatalogReply::Unit)
        }
    }
    #[test]
    fn cancelled_opaque_sync_backend_drains_then_quarantines_queued_work() {
        let state = Arc::new(State::default());
        let registry =
            DriverRegistry::new([Arc::new(Factory(state.clone())) as Arc<dyn DriverFactory>])
                .unwrap();
        let candidate = Candidate {
            endpoint: Endpoint {
                scheme: "opaque".into(),
                address: "fixture".into(),
            },
            identity: Identity::default(),
        };
        let h = registry
            .open(
                &candidate,
                &Selection {
                    driver_id: Some("test.opaque".into()),
                    ..Default::default()
                },
                &BTreeSet::new(),
                ExecutionMode::Sync,
                ConnectionOwnership::Owned,
            )
            .unwrap();
        let flag = CancellationFlag::default();
        let first = std::thread::spawn({
            let (h, f) = (h.clone(), flag.clone());
            move || h.invoke_cancellable(CatalogRequest::SwitchOpenAll, &f)
        });
        let start = Instant::now();
        while !state.gate.lock().unwrap().0 {
            assert!(start.elapsed() < Duration::from_secs(5));
            std::thread::yield_now();
        }
        flag.cancel();
        assert!(!first.is_finished());
        let second = std::thread::spawn({
            let h = h.clone();
            move || h.invoke(CatalogRequest::SwitchOpenAll)
        });
        while h.pending_operations() == 0 {
            assert!(start.elapsed() < Duration::from_secs(5));
            std::thread::yield_now();
        }
        {
            let mut g = state.gate.lock().unwrap();
            assert_eq!(g.2, 1);
            g.1 = true;
            state.wake.notify_all();
        }
        assert_eq!(
            first.join().unwrap().unwrap_err().kind,
            ErrorKind::Cancelled
        );
        assert_eq!(
            second.join().unwrap().unwrap_err().kind,
            ErrorKind::SessionNeedsRecovery
        );
        assert_eq!(state.gate.lock().unwrap().2, 1);
        h.close(false).unwrap();
    }
}
