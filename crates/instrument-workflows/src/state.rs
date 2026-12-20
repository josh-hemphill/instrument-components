use crate::*;
use instrument_api::{catalog::*, Operation};
use instrument_runtime::RegistrationSnapshot;
use std::{
    collections::BTreeSet,
    sync::{
        atomic::{AtomicU64, Ordering},
        Arc, Mutex, MutexGuard,
    },
};
static NEXT_ID: AtomicU64 = AtomicU64::new(1);
#[allow(deprecated)] // fetch_update remains compatible with the crate MSRV (1.85)
pub(crate) fn identity() -> WorkflowResult<u64> {
    NEXT_ID
        .fetch_update(Ordering::Relaxed, Ordering::Relaxed, |v| v.checked_add(1))
        .map_err(|_| {
            WorkflowError::new(
                WorkflowErrorCode::Incomplete,
                "client identity space exhausted",
            )
        })
}
pub(crate) fn err(code: WorkflowErrorCode, message: &str) -> WorkflowError {
    WorkflowError::new(code, message)
}
pub(crate) fn clean(backend: BackendOwnership) -> bool {
    matches!(
        backend,
        BackendOwnership::None | BackendOwnership::SweepConsumed
    )
}
pub(crate) struct Owner {
    pub id: u64,
    pub disposed: bool,
    pub captured: bool,
    pub required: BTreeSet<CatalogOperation>,
    pub dispatches: Vec<DispatchReceipt>,
    pub payload_cost: usize,
    pub sub_owner: Option<u64>,
}
pub(crate) struct Data {
    pub owner: Option<Owner>,
    pub active: Option<u64>,
    pub provider_possible: bool,
    pub backend: BackendOwnership,
    pub quarantined: bool,
    pub closing: Option<bool>,
    pub closed: bool,
    pub close_version: u64,
    pub last: Option<DispatchReceipt>,
    #[cfg(feature = "async")]
    pub pending: Option<Pending>,
}
#[cfg(feature = "async")]
pub(crate) struct Pending {
    pub receipt: instrument_runtime::WorkerCatalogReceipt,
    pub operation: CatalogOperation,
    pub role: CatalogLifecycleRole,
    pub before: BackendOwnership,
    pub owner: Option<u64>,
    pub call: u64,
    pub draining: bool,
    pub abandoned: bool,
}
pub(crate) struct Shared {
    pub binding: BindingContext,
    pub operations: BTreeSet<Operation>,
    pub registration: RegistrationSnapshot,
    pub data: Mutex<Data>,
}
impl Shared {
    pub fn new(
        binding: BindingContext,
        operations: BTreeSet<Operation>,
        registration: RegistrationSnapshot,
    ) -> Arc<Self> {
        Arc::new(Self {
            binding,
            operations,
            registration,
            data: Mutex::new(Data {
                owner: None,
                active: None,
                provider_possible: false,
                backend: BackendOwnership::None,
                quarantined: false,
                closing: None,
                closed: false,
                close_version: 0,
                last: None,
                #[cfg(feature = "async")]
                pending: None,
            }),
        })
    }
    pub fn lock(&self) -> MutexGuard<'_, Data> {
        self.data.lock().unwrap_or_else(|p| p.into_inner())
    }
    pub fn snapshot(&self) -> ClientSnapshot {
        self.snapshot_locked(&self.lock())
    }
    pub fn snapshot_locked(&self, d: &Data) -> ClientSnapshot {
        ClientSnapshot {
            binding: self.binding.clone(),
            health: if d.closed {
                ClientHealth::Closed
            } else if d.closing.is_some() {
                ClientHealth::Closing
            } else if d.quarantined {
                ClientHealth::Quarantined
            } else if d.active.is_some() {
                ClientHealth::Active
            } else if d.owner.is_some() {
                ClientHealth::Reserved
            } else {
                ClientHealth::Idle
            },
            backend: d.backend,
            call_active: d.active.is_some(),
            last_dispatch: d.last.clone(),
        }
    }
    pub fn require(&self, operations: &BTreeSet<CatalogOperation>) -> WorkflowResult<()> {
        for &operation in operations {
            if !self.operations.contains(&operation.runtime_operation()) {
                return Err(instrument_api::DriverError::new(
                    instrument_api::ErrorKind::UnsupportedOperation,
                    format!("effective capabilities lack {operation:?}"),
                )
                .into());
            }
        }
        Ok(())
    }
    pub fn reserve(&self, required: BTreeSet<CatalogOperation>) -> WorkflowResult<u64> {
        self.require(&required)?;
        if required
            .iter()
            .any(|&o| lifecycle_role(o) == CatalogLifecycleRole::UnsupportedCrossCall)
        {
            return Err(err(
                WorkflowErrorCode::UnsupportedLifecycle,
                "operation has no owned lifecycle contract",
            ));
        }
        let id = identity()?;
        let mut d = self.lock();
        Self::available(&d)?;
        if d.owner.is_some() {
            return Err(err(
                WorkflowErrorCode::Reserved,
                "another reservation owns client",
            ));
        }
        d.owner = Some(Owner {
            id,
            disposed: false,
            captured: false,
            required,
            dispatches: Vec::new(),
            payload_cost: 0,
            sub_owner: None,
        });
        Ok(id)
    }
    pub fn available(d: &Data) -> WorkflowResult<()> {
        if d.closing.is_some() {
            Err(err(WorkflowErrorCode::Closing, "close requested"))
        } else if d.active.is_some() {
            Err(err(
                WorkflowErrorCode::Busy,
                "logical call still active; admission never queues",
            ))
        } else if d.quarantined {
            Err(err(
                WorkflowErrorCode::Quarantined,
                "uncertain ownership requires authorized retirement or close",
            ))
        } else {
            Ok(())
        }
    }
    pub fn admit(
        self: &Arc<Self>,
        request: &CatalogRequest,
        owner: Option<u64>,
        retirement: bool,
        sub_owner: Option<u64>,
    ) -> WorkflowResult<Permit> {
        request.validate()?;
        let operation = request.operation();
        let role = lifecycle_role(operation);
        self.require(&[operation].into())?;
        let call = identity()?;
        // Bounds retained structured request payloads as well as receipt counts.
        let cost = request
            .arguments()
            .iter()
            .map(|a| match a {
                (_, Argument::ChannelSelection(s)) => s.channels().len().saturating_mul(4),
                (_, Argument::Symbol(s)) => s.len(),
                _ => 16,
            })
            .sum::<usize>()
            .max(16);
        let mut d = self.lock();
        if retirement {
            if d.closing.is_some() {
                return Err(err(WorkflowErrorCode::Closing, "close requested"));
            }
            if d.active.is_some() {
                return Err(err(WorkflowErrorCode::Busy, "cannot retire active work"));
            }
        } else {
            Self::available(&d)?;
        }
        if d.owner.as_ref().map(|o| o.id) != owner {
            return Err(err(WorkflowErrorCode::Reserved, "reservation mismatch"));
        }
        if let Some(o) = &d.owner {
            if (o.disposed && !retirement) || o.sub_owner != sub_owner {
                return Err(err(
                    WorkflowErrorCode::InvalidOwner,
                    "owner disposed or cleanup claimed",
                ));
            }
            if !retirement && !o.required.contains(&operation) {
                return Err(err(
                    WorkflowErrorCode::InvalidPlan,
                    "outside declared requirements",
                ));
            }
            if o.dispatches.len()
                >= (if retirement {
                    1_000_097
                } else if sub_owner.is_some() {
                    1_000_096
                } else {
                    1_000_032
                })
                || !retirement
                    && o.payload_cost.saturating_add(cost)
                        > (if sub_owner.is_some() {
                            32_270_000
                        } else {
                            32_000_000
                        })
            {
                return Err(err(
                    WorkflowErrorCode::InvalidPlan,
                    "bounded dispatch journal exhausted; close remains available",
                ));
            }
        }
        let before = d.backend;
        if !retirement && !role_allowed(role, before, owner.is_some()) {
            return Err(err(
                WorkflowErrorCode::UnsupportedLifecycle,
                "operation cannot run in this backend lifecycle",
            ));
        }
        d.active = Some(call);
        d.provider_possible = false;
        if let Some(o) = &mut d.owner {
            o.payload_cost += cost;
        }
        Ok(Permit {
            shared: self.clone(),
            owner,
            role,
            before,
            operation,
            call,
            retirement,
            sub_owner,
            dependencies: Vec::new(),
            check_ambient: false,
            scope_transition: None,
            finished: false,
        })
    }
    pub fn dispose_owner(&self, id: u64) -> ClientSnapshot {
        let mut d = self.lock();
        if let Some(o) = d.owner.as_mut().filter(|o| o.id == id) {
            o.disposed = true;
            if d.provider_possible
                || !clean(d.backend)
                || d.owner.as_ref().is_some_and(|o| o.sub_owner.is_some())
            {
                d.quarantined = true;
            } else if d.active.is_none() {
                d.owner = None;
            }
        }
        self.snapshot_locked(&d)
    }
    pub fn complete(&self, id: u64) -> WorkflowResult<ClientSnapshot> {
        let mut d = self.lock();
        Self::available(&d)?;
        let o = d
            .owner
            .as_ref()
            .filter(|o| o.id == id && !o.disposed && o.sub_owner.is_none())
            .ok_or_else(|| err(WorkflowErrorCode::InvalidOwner, "not current reservation"))?;
        if !(clean(d.backend) || d.backend == BackendOwnership::ScopeComplete && o.captured) {
            return Err(err(
                WorkflowErrorCode::Incomplete,
                "acquired backend state is not accepted/retired",
            ));
        }
        if d.backend == BackendOwnership::ScopeComplete {
            d.backend = BackendOwnership::None;
        }
        d.owner = None;
        Ok(self.snapshot_locked(&d))
    }
    pub fn journal(&self, id: u64) -> Vec<DispatchReceipt> {
        self.lock()
            .owner
            .as_ref()
            .filter(|o| o.id == id)
            .map(|o| o.dispatches.clone())
            .unwrap_or_default()
    }
    pub fn quarantine(&self, id: u64) {
        let mut d = self.lock();
        if d.owner.as_ref().is_some_and(|o| o.id == id) {
            d.quarantined = true;
        }
    }
    pub fn request_close(&self, shutdown: bool) -> bool {
        let mut d = self.lock();
        if d.closing.is_none() {
            d.close_version += 1;
        }
        *d.closing.get_or_insert(shutdown)
    }
    pub fn record_close(&self, resource: &instrument_runtime::ResourceReleaseSnapshot) {
        let mut d = self.lock();
        if resource.resource_terminal {
            if !d.closed {
                d.close_version += 1;
            }
            d.closed = true;
            d.backend = if resource.release_result.as_ref().is_some_and(Result::is_ok) {
                BackendOwnership::Closed
            } else {
                BackendOwnership::Unknown
            };
        }
    }
}
fn role_allowed(role: CatalogLifecycleRole, b: BackendOwnership, owner: bool) -> bool {
    use CatalogLifecycleRole as R;
    match role {
        R::UnsupportedCrossCall => false,
        R::Atomic | R::Configuration | R::ExplicitRetirement => clean(b),
        R::PollBegin | R::ScopeSingle | R::SweepSingle | R::FreshTimeCapture => owner && clean(b),
        R::PollRead | R::PollEnd => owner && b == BackendOwnership::PollingActive,
        R::ScopeWait | R::ScopePoll | R::ScopeAbort => owner && b == BackendOwnership::ScopePending,
        R::ScopeFetch => owner && b == BackendOwnership::ScopeComplete,
        R::SweepReady => {
            owner
                && matches!(
                    b,
                    BackendOwnership::SweepPending | BackendOwnership::SweepComplete
                )
        }
        R::SweepFetch => owner && b == BackendOwnership::SweepComplete,
    }
}
pub(crate) struct Permit {
    pub shared: Arc<Shared>,
    pub owner: Option<u64>,
    pub role: CatalogLifecycleRole,
    pub before: BackendOwnership,
    pub operation: CatalogOperation,
    pub call: u64,
    pub retirement: bool,
    pub sub_owner: Option<u64>,
    pub dependencies: Vec<Authority>,
    pub check_ambient: bool,
    pub scope_transition: Option<BackendOwnership>,
    pub finished: bool,
}
impl Permit {
    pub fn admission(&self) -> Admission {
        Admission {
            shared: self.shared.clone(),
            owner: self.owner,
            call: self.call,
            retirement: self.retirement,
            sub_owner: self.sub_owner,
            dependencies: self.dependencies.clone(),
        }
    }
    pub fn provider_starting(&self) -> WorkflowResult<()> {
        self.admission().validate()
    }
    pub fn finish(&mut self, receipt: DispatchReceipt, value: Option<&CatalogReply>) {
        let mut d = self.shared.lock();
        if d.active != Some(self.call) {
            self.finished = true;
            return;
        }
        d.provider_possible = false;
        d.last = Some(receipt.clone());
        if let Some(o) = &mut d.owner {
            if Some(o.id) == self.owner {
                o.dispatches.push(receipt.clone());
            }
        }
        if !d.closed {
            if receipt.value_validated && receipt.disposition == DispatchDisposition::Completed {
                d.backend = if self.retirement {
                    BackendOwnership::None
                } else {
                    match self.role {
                        CatalogLifecycleRole::PollBegin => BackendOwnership::PollingActive,
                        CatalogLifecycleRole::PollEnd
                        | CatalogLifecycleRole::ExplicitRetirement => BackendOwnership::None,
                        CatalogLifecycleRole::ScopeSingle => {
                            if let Some(owner) = &mut d.owner {
                                owner.captured = false;
                            }
                            BackendOwnership::ScopePending
                        }
                        CatalogLifecycleRole::ScopeWait => BackendOwnership::ScopeComplete,
                        CatalogLifecycleRole::ScopePoll | CatalogLifecycleRole::ScopeAbort => {
                            // The runtime receipt proves a reply, not timely acceptance by this owner.
                            // Retain pending ownership until the caller's deadline and stop checks pass.
                            self.scope_transition = Some(match (self.role, value) {
                                (
                                    CatalogLifecycleRole::ScopePoll,
                                    Some(CatalogReply::Boolean(true)),
                                ) => BackendOwnership::ScopeComplete,
                                (
                                    CatalogLifecycleRole::ScopePoll,
                                    Some(CatalogReply::Boolean(false)),
                                ) => BackendOwnership::ScopePending,
                                (CatalogLifecycleRole::ScopeAbort, Some(CatalogReply::Unit)) => {
                                    BackendOwnership::None
                                }
                                _ => BackendOwnership::Unknown,
                            });
                            self.before
                        }
                        CatalogLifecycleRole::SweepSingle => BackendOwnership::SweepPending,
                        CatalogLifecycleRole::SweepReady => {
                            if !matches!(value, Some(CatalogReply::Boolean(false))) {
                                BackendOwnership::SweepComplete
                            } else {
                                BackendOwnership::SweepPending
                            }
                        }
                        CatalogLifecycleRole::SweepFetch
                        | CatalogLifecycleRole::FreshTimeCapture => BackendOwnership::SweepConsumed,
                        _ => self.before,
                    }
                };
                if self.retirement && receipt.runtime_recovery_required != Some(true) {
                    d.quarantined = false;
                    d.owner = None;
                }
            } else if receipt.disposition == DispatchDisposition::UncertainAfterDispatch {
                d.backend = BackendOwnership::Unknown;
                d.quarantined = true;
            }
            if receipt.runtime_recovery_required == Some(true) {
                d.quarantined = true;
            }
        }
        self.finished = true;
    }
    pub fn accept(&mut self) -> WorkflowResult<()> {
        let mut d = self.shared.lock();
        if d.closing.is_some() && self.owner.is_some() && !self.retirement {
            return Err(err(
                WorkflowErrorCode::Closing,
                "close won before result acceptance",
            ));
        }
        if d.active != Some(self.call)
            || (!self.retirement
                && (d.owner.as_ref().map(|o| o.id) != self.owner
                    || d.owner.as_ref().is_some_and(|o| o.disposed)))
        {
            return Err(err(WorkflowErrorCode::InvalidOwner, "result owner revoked"));
        }
        if let Some(next) = self.scope_transition {
            if d.quarantined || next == BackendOwnership::Unknown {
                return Err(err(
                    WorkflowErrorCode::Quarantined,
                    "unverified scope transition",
                ));
            }
            d.backend = next;
            self.scope_transition = None;
        }
        if self.role == CatalogLifecycleRole::ScopeFetch {
            if let Some(o) = &mut d.owner {
                o.captured = true;
            }
        }
        Ok(())
    }
}
impl Drop for Permit {
    fn drop(&mut self) {
        let mut d = self.shared.lock();
        if d.active != Some(self.call) {
            return;
        }
        if self.scope_transition.is_some() && !d.closed {
            // A late/cancelled reply can authorize neither capture nor a clean abort.
            d.backend = BackendOwnership::Unknown;
            d.quarantined = true;
        }
        if !self.finished && d.provider_possible {
            d.quarantined = true;
            d.backend = BackendOwnership::Unknown;
            #[cfg(feature = "async")]
            if let Some(pending) = d.pending.as_mut() {
                pending.abandoned = true;
                return;
            }
        }
        d.active = None;
        d.provider_possible = false;
        if d.owner.as_ref().is_some_and(|o| o.disposed) && !d.quarantined && clean(d.backend) {
            d.owner = None;
        }
    }
}
impl Shared {
    pub fn validate_owner(&self, id: u64) -> WorkflowResult<()> {
        let d = self.lock();
        if d.closing.is_some() {
            return Err(err(WorkflowErrorCode::Closing, "close requested"));
        }
        if d.owner
            .as_ref()
            .is_none_or(|o| o.id != id || o.disposed || o.sub_owner.is_some())
        {
            return Err(err(
                WorkflowErrorCode::InvalidOwner,
                "reservation revoked or claimed",
            ));
        }
        Ok(())
    }
    pub fn enter_delay(self: &Arc<Self>, id: u64) -> WorkflowResult<Permit> {
        let call = identity()?;
        let mut d = self.lock();
        Self::available(&d)?;
        let o = d
            .owner
            .as_ref()
            .filter(|o| o.id == id && !o.disposed && o.sub_owner.is_none())
            .ok_or_else(|| {
                err(
                    WorkflowErrorCode::InvalidOwner,
                    "reservation revoked or claimed",
                )
            })?;
        let _ = o;
        d.active = Some(call);
        d.provider_possible = false;
        Ok(Permit {
            shared: self.clone(),
            owner: Some(id),
            role: CatalogLifecycleRole::Atomic,
            before: d.backend,
            operation: CatalogOperation::QueryIdentity,
            call,
            retirement: false,
            sub_owner: None,
            dependencies: Vec::new(),
            check_ambient: false,
            scope_transition: None,
            finished: true,
        })
    }
}

#[derive(Clone)]
pub(crate) struct Authority {
    pub shared: Arc<Shared>,
    pub owner: u64,
    pub marker: u64,
    pub blocked: bool,
}
impl Authority {
    pub fn eligible(&self, d: &Data, current: Option<(u64, u64)>) -> bool {
        !self.blocked
            && d.owner.as_ref().is_some_and(|o| {
                o.id == self.owner && !o.disposed && o.sub_owner == Some(self.marker)
            })
            && d.closing.is_none()
            && !d.quarantined
            && clean(d.backend)
            && (d.active.is_none()
                || current.is_some_and(|(id, call)| {
                    id == self.shared.binding.client_id && d.active == Some(call)
                }))
    }
    pub fn is_eligible(&self) -> bool {
        self.eligible(&self.shared.lock(), None)
    }
}
pub(crate) struct Admission {
    pub shared: Arc<Shared>,
    pub owner: Option<u64>,
    pub call: u64,
    pub retirement: bool,
    pub sub_owner: Option<u64>,
    pub dependencies: Vec<Authority>,
}
impl Admission {
    pub fn validate(&self) -> WorkflowResult<()> {
        let mut states: Vec<_> = self
            .dependencies
            .iter()
            .map(|a| a.shared.clone())
            .chain([self.shared.clone()])
            .collect();
        states.sort_by_key(|s| s.binding.client_id);
        states.dedup_by_key(|s| s.binding.client_id);
        let mut guards: Vec<_> = states.iter().map(|s| s.lock()).collect();
        let target = states
            .iter()
            .position(|s| s.binding.client_id == self.shared.binding.client_id)
            .unwrap();
        let d = &guards[target];
        if d.closing.is_some() {
            return Err(err(
                WorkflowErrorCode::Closing,
                "close won before backend admission",
            ));
        }
        if d.active != Some(self.call)
            || d.owner.as_ref().map(|o| o.id) != self.owner
            || d.owner
                .as_ref()
                .is_some_and(|o| (o.disposed && !self.retirement) || o.sub_owner != self.sub_owner)
        {
            return Err(err(
                WorkflowErrorCode::InvalidOwner,
                "logical owner revoked before backend admission",
            ));
        }
        if d.quarantined && !self.retirement {
            return Err(err(WorkflowErrorCode::Quarantined, "owned state fenced"));
        }
        for a in &self.dependencies {
            let i = states
                .iter()
                .position(|s| s.binding.client_id == a.shared.binding.client_id)
                .unwrap();
            if !a.eligible(&guards[i], Some((self.shared.binding.client_id, self.call))) {
                return Err(err(
                    WorkflowErrorCode::PrerequisiteRevoked,
                    "prerequisite authority revoked before backend admission",
                ));
            }
        }
        guards[target].provider_possible = true;
        Ok(())
    }
}
#[cfg(feature = "async")]
impl instrument_runtime::InvocationAdmission for Admission {
    fn allow(&self) -> bool {
        self.validate().is_ok()
    }
}

pub(crate) fn check_authorities(
    authorities: &[Authority],
    current: Option<(u64, u64)>,
) -> WorkflowResult<()> {
    let mut states: Vec<_> = authorities.iter().map(|a| a.shared.clone()).collect();
    states.sort_by_key(|s| s.binding.client_id);
    states.dedup_by_key(|s| s.binding.client_id);
    let guards: Vec<_> = states.iter().map(|s| s.lock()).collect();
    for a in authorities {
        let i = states
            .iter()
            .position(|s| s.binding.client_id == a.shared.binding.client_id)
            .unwrap();
        if !a.eligible(&guards[i], current) {
            return Err(err(
                WorkflowErrorCode::PrerequisiteRevoked,
                "prerequisite authority revoked before action acceptance",
            ));
        }
    }
    Ok(())
}
impl Shared {
    pub fn close_receipt(
        &self,
        read: impl Fn() -> (
            instrument_runtime::ResourceReleaseSnapshot,
            Option<instrument_api::Result<()>>,
        ),
    ) -> ClientCloseReceipt {
        loop {
            let version = self.lock().close_version;
            let (resource, outcome) = read();
            self.record_close(&resource);
            let d = self.lock();
            if d.close_version != version {
                continue;
            }
            return ClientCloseReceipt {
                binding: self.binding.clone(),
                requested: d.closing.is_some(),
                require_shutdown: d.closing,
                observed_close_terminal: outcome.is_some(),
                close_failure: outcome.and_then(Result::err),
                resource,
            };
        }
    }
}
