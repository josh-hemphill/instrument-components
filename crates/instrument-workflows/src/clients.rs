use crate::{
    budget::Budget,
    state::{err, identity, Permit, Shared},
    *,
};
use instrument_api::{
    cancellation::{self, CancellationFlag},
    catalog::*,
    Candidate, ConnectionOwnership, DriverError, ErrorKind, ExecutionMode, Operation,
};
use instrument_runtime::{
    DeviceHandle, DriverRegistry, RegistrationSnapshot, ResourceReleaseSnapshot, ScopeDispatch,
    Selection,
};
use std::{collections::BTreeSet, sync::Arc};

pub(crate) enum CallPolicy<'a> {
    Normal,
    Retirement,
    FreshCleanup,
    Cleanup {
        marker: u64,
        dependencies: &'a [crate::state::Authority],
    },
}
impl<'a> CallPolicy<'a> {
    fn is_fresh(&self) -> bool {
        matches!(self, Self::FreshCleanup | Self::Cleanup { .. })
    }
    fn parts(self) -> (bool, Option<u64>, &'a [crate::state::Authority]) {
        match self {
            Self::Normal => (false, None, &[]),
            Self::Retirement => (true, None, &[]),
            Self::FreshCleanup => (false, None, &[]),
            Self::Cleanup {
                marker,
                dependencies,
            } => (false, Some(marker), dependencies),
        }
    }
}

pub(crate) fn requirements(
    required: impl IntoIterator<Item = CatalogOperation>,
) -> WorkflowResult<BTreeSet<CatalogOperation>> {
    let mut result = BTreeSet::new();
    for (n, o) in required.into_iter().enumerate() {
        if n >= KNOWN_ROLES.len() {
            return Err(err(
                WorkflowErrorCode::InvalidPlan,
                "too many required operations",
            ));
        }
        result.insert(o);
    }
    Ok(result)
}
fn binding(
    candidate: &Candidate,
    registration: &RegistrationSnapshot,
    mode: ExecutionMode,
    ownership: ConnectionOwnership,
) -> WorkflowResult<BindingContext> {
    Ok(BindingContext {
        client_id: identity()?,
        driver_id: registration.evidence.driver_id.clone(),
        endpoint: candidate.endpoint.clone(),
        mode,
        ownership,
    })
}
pub(crate) struct Outcome {
    pub value: Option<CatalogReply>,
    pub failure: Option<WorkflowError>,
    pub receipt: DispatchReceipt,
    pub permit: Permit,
}
impl Outcome {
    pub fn accepted(
        &mut self,
        budget: Option<&Budget>,
        stop: &CancellationFlag,
    ) -> WorkflowResult<CatalogReply> {
        if let Some(failure) = self.failure.take() {
            return Err(failure);
        }
        if let Some(budget) = budget {
            if self.receipt.disposition == DispatchDisposition::NeverDispatched {
                budget.check(stop)?;
            } else {
                budget.check_after_dispatch(stop)?;
                if self.permit.role == CatalogLifecycleRole::ScopePoll {
                    budget.check_scope_reply()?;
                }
            }
        } else if stop.is_cancelled() {
            return Err(DriverError::new(
                ErrorKind::Cancelled,
                "caller stopped before result publication",
            )
            .into());
        }
        if self.permit.check_ambient {
            cancellation::check(self.receipt.disposition != DispatchDisposition::NeverDispatched)?;
        }
        self.permit.accept()?;
        self.value
            .take()
            .ok_or_else(|| err(WorkflowErrorCode::Incomplete, "missing validated reply"))
    }
}
fn caller_cancelled(permit: &Permit, stop: &CancellationFlag) -> bool {
    stop.is_cancelled()
        || permit.check_ambient
            && crate::budget::host_call(|| cancellation::capture().is_cancelled()).unwrap_or(false)
}
fn scope_outcome(
    permit: Permit,
    request: CatalogRequest,
    result: instrument_api::Result<ScopeDispatch>,
    recovery: Option<bool>,
    stop: &CancellationFlag,
) -> Outcome {
    let failure = match result {
        Ok(ScopeDispatch::Expired) => err(
            WorkflowErrorCode::Deadline,
            "scope operation expired at provider admission",
        ),
        Ok(ScopeDispatch::Cancelled(error)) => WorkflowError::from(error).with_caller_stop(true),
        Ok(ScopeDispatch::Reply(reply)) => {
            return opaque(permit, request, Ok(reply), recovery, stop)
        }
        Err(error) => return opaque(permit, request, Err(error), recovery, stop),
    };
    undispatched(permit, failure, stop, true)
}
fn local(permit: Permit, failure: WorkflowError, stop: &CancellationFlag) -> Outcome {
    undispatched(permit, failure, stop, false)
}
fn undispatched(
    mut permit: Permit,
    failure: WorkflowError,
    stop: &CancellationFlag,
    runtime_attempted: bool,
) -> Outcome {
    let receipt = DispatchReceipt {
        operation: permit.operation,
        disposition: DispatchDisposition::NeverDispatched,
        value_validated: false,
        provider_terminal: true,
        runtime_recovery_required: None,
        caller_cancellation: caller_cancelled(&permit, stop),
        runtime_generation: None,
        job_id: None,
        runtime_admission_attempted: Some(runtime_attempted),
        backend_started: Some(false),
        driver_reported_cancelled_before_dispatch: Some(false),
        deadline_before_dispatch: failure.code == WorkflowErrorCode::Deadline,
        actual_request: None,
    };
    permit.finish(receipt.clone(), None);
    Outcome {
        value: None,
        failure: Some(failure),
        receipt,
        permit,
    }
}
fn opaque(
    mut permit: Permit,
    request: CatalogRequest,
    result: instrument_api::Result<CatalogReply>,
    recovery: Option<bool>,
    stop: &CancellationFlag,
) -> Outcome {
    let disposition = if result.is_ok() {
        DispatchDisposition::Completed
    } else if result
        .as_ref()
        .err()
        .is_some_and(|e| e.kind == ErrorKind::CancelledBeforeDispatch)
    {
        DispatchDisposition::NeverDispatched
    } else {
        DispatchDisposition::UncertainAfterDispatch
    };
    let receipt = DispatchReceipt {
        operation: request.operation(),
        disposition,
        value_validated: result.is_ok(),
        provider_terminal: true,
        runtime_recovery_required: recovery,
        caller_cancellation: caller_cancelled(&permit, stop),
        runtime_generation: None,
        job_id: None,
        runtime_admission_attempted: None,
        backend_started: None,
        driver_reported_cancelled_before_dispatch: None,
        deadline_before_dispatch: false,
        actual_request: Some(request),
    };
    permit.finish(receipt.clone(), result.as_ref().ok());
    let (value, failure) = match result {
        Ok(value) => (Some(value), None),
        Err(failure) => (
            None,
            Some(WorkflowError::from(failure).with_caller_stop(receipt.caller_cancellation)),
        ),
    };
    Outcome {
        value,
        failure,
        receipt,
        permit,
    }
}
/// Fresh private registry-open handle. Exclusion covers this client and its
/// generated views, not separate handles, processes, or front-panel changes.
pub struct SyncDeviceClient {
    pub(crate) handle: DeviceHandle,
    pub(crate) shared: Arc<Shared>,
}
impl SyncDeviceClient {
    pub fn open(
        registry: &DriverRegistry,
        candidate: &Candidate,
        selection: &Selection,
        required: impl IntoIterator<Item = CatalogOperation>,
        ownership: ConnectionOwnership,
    ) -> WorkflowResult<Self> {
        let required = requirements(required)?;
        let registration = registry.inspect(candidate, selection)?;
        let binding = binding(candidate, &registration, ExecutionMode::Sync, ownership)?;
        cancellation::check(false)?;
        let handle = registry.open(
            candidate,
            selection,
            &required.iter().map(|o| o.runtime_operation()).collect(),
            ExecutionMode::Sync,
            ownership,
        )?;
        if let Err(primary) = cancellation::check(true) {
            let cleanup = handle.close(false);
            return Err(match cleanup {
                Ok(()) => primary,
                Err(cleanup) => DriverError::new(
                    ErrorKind::DriverContractViolation,
                    format!("open failed: {primary}; resource cleanup failed: {cleanup}"),
                ),
            }
            .into());
        }
        let shared = Shared::new(binding, handle.operations().clone(), registration);
        Ok(Self { handle, shared })
    }
    pub fn binding(&self) -> &BindingContext {
        &self.shared.binding
    }
    pub fn operations(&self) -> &BTreeSet<Operation> {
        &self.shared.operations
    }
    pub fn snapshot(&self) -> ClientSnapshot {
        self.shared
            .record_close(&self.handle.resource_release_snapshot());
        self.shared.snapshot()
    }
    pub fn close_receipt(&self) -> ClientCloseReceipt {
        self.shared.close_receipt(|| {
            let outcome = self.handle.close_outcome_snapshot();
            (self.handle.resource_release_snapshot(), outcome)
        })
    }
    pub fn resource_release_snapshot(&self) -> ResourceReleaseSnapshot {
        self.handle.resource_release_snapshot()
    }
    pub fn request_close(&self, shutdown: bool) {
        let policy = self.shared.request_close(shutdown);
        self.handle.request_close(policy);
    }
    pub fn close(&self, shutdown: bool) -> WorkflowResult<()> {
        let _join = self.handle.begin_close_join()?;
        let policy = self.shared.request_close(shutdown);
        self.handle.request_close(policy);
        let result = self.handle.close(policy);
        self.shared
            .record_close(&self.handle.resource_release_snapshot());
        result?;
        if shutdown && !policy {
            return Err(DriverError::new(
                ErrorKind::Shutdown,
                "cannot strengthen first close policy",
            )
            .into());
        }
        Ok(())
    }
    pub fn try_invoke(
        &self,
        request: CatalogRequest,
        stop: &CancellationFlag,
    ) -> WorkflowResult<CatalogReply> {
        self.call(request, None, stop, None, CallPolicy::Normal)?
            .accepted(None, stop)
    }
    pub(crate) fn call(
        &self,
        mut request: CatalogRequest,
        owner: Option<u64>,
        stop: &CancellationFlag,
        budget: Option<&Arc<Budget>>,
        policy: CallPolicy<'_>,
    ) -> WorkflowResult<Outcome> {
        let fresh = policy.is_fresh();
        let (retirement, sub_owner, dependencies) = policy.parts();
        // Keep the ambient sync cancellation scope; explicit stop adds to it.
        cancellation::check(false)?;
        let mut permit = self.shared.admit(&request, owner, retirement, sub_owner)?;
        permit.check_ambient = !fresh;
        permit.dependencies = dependencies.to_vec();
        let prepared = (|| {
            if let Some(budget) = budget {
                budget.check_admission(&request, stop)?;
                request = budget.readiness(request.clone())?;
            }
            if stop.is_cancelled() {
                return Err(DriverError::new(
                    ErrorKind::CancelledBeforeDispatch,
                    "caller stopped before admission",
                )
                .into());
            }
            permit.provider_starting()
        })();
        if let Err(failure) = prepared {
            return Ok(local(permit, failure, stop));
        }
        let result = if stop.is_cancelled() {
            Err(DriverError::new(
                ErrorKind::CancelledBeforeDispatch,
                "caller stopped before runtime admission",
            ))
        } else {
            // Scope composition checks the captured outer probe before entering
            // the explicit flag; subsequent checks observe both through this probe.
            let outer = cancellation::capture();
            let flag = stop.clone();
            let _scope = cancellation::Scope::enter(Arc::new(move || {
                flag.is_cancelled() || outer.is_cancelled()
            }));
            if let Some(budget) = budget.filter(|b| b.scope_limit(&request).is_some()) {
                let ticket = match budget.deadline(&request) {
                    Ok(ticket) => ticket,
                    Err(failure) => return Ok(local(permit, failure, stop)),
                };
                let result = self.handle.try_scope_before(request.clone(), ticket);
                return Ok(scope_outcome(permit, request, result, None, stop));
            } else {
                CatalogExecutor::invoke(&self.handle, request.clone())
            }
        };
        // Opaque sync/native errors cannot reconstruct hidden commits.
        permit.finished = false;
        Ok(opaque(permit, request, result, None, stop))
    }
}
impl CatalogExecutor for SyncDeviceClient {
    fn invoke(&self, request: CatalogRequest) -> instrument_api::Result<CatalogReply> {
        self.try_invoke(request, &CancellationFlag::default())
            .map_err(WorkflowError::into_driver)
    }
}

#[cfg(feature = "async")]
mod asynchronous {
    use super::*;
    use crate::budget::host_call;
    use instrument_api::{catalog::AsyncCatalogExecutor, DriverFuture};
    use instrument_runtime::{NativeDeviceHandle, WorkerDeviceHandle, WorkerInvocationReceipt};
    use std::{
        future::Future,
        pin::Pin,
        task::{Context, Poll},
    };
    pub(crate) enum AsyncHandle {
        Native(NativeDeviceHandle),
        Worker(WorkerDeviceHandle),
    }
    pub struct AsyncDeviceClient {
        pub(crate) handle: AsyncHandle,
        pub(crate) shared: Arc<Shared>,
    }
    impl AsyncDeviceClient {
        pub async fn open_native(
            registry: &DriverRegistry,
            candidate: &Candidate,
            selection: &Selection,
            required: impl IntoIterator<Item = CatalogOperation>,
            ownership: ConnectionOwnership,
        ) -> WorkflowResult<Self> {
            let required = requirements(required)?;
            let registration = registry.inspect(candidate, selection)?;
            let binding = binding(
                candidate,
                &registration,
                ExecutionMode::NativeAsync,
                ownership,
            )?;
            let handle = registry
                .open_native(
                    candidate,
                    selection,
                    &required.iter().map(|o| o.runtime_operation()).collect(),
                    ownership,
                )
                .await?;
            let shared = Shared::new(binding, handle.operations().clone(), registration);
            Ok(Self {
                handle: AsyncHandle::Native(handle),
                shared,
            })
        }
        pub async fn open_worker(
            registry: &DriverRegistry,
            candidate: &Candidate,
            selection: &Selection,
            required: impl IntoIterator<Item = CatalogOperation>,
            ownership: ConnectionOwnership,
        ) -> WorkflowResult<Self> {
            let required = requirements(required)?;
            let registration = registry.inspect(candidate, selection)?;
            let binding = binding(
                candidate,
                &registration,
                ExecutionMode::WorkerAsync,
                ownership,
            )?;
            let handle = registry
                .open_worker(
                    candidate,
                    selection,
                    &required.iter().map(|o| o.runtime_operation()).collect(),
                    ownership,
                )
                .await?;
            let shared = Shared::new(binding, handle.operations().clone(), registration);
            Ok(Self {
                handle: AsyncHandle::Worker(handle),
                shared,
            })
        }
        pub fn binding(&self) -> &BindingContext {
            &self.shared.binding
        }
        pub fn operations(&self) -> &BTreeSet<Operation> {
            &self.shared.operations
        }
        pub fn close_receipt(&self) -> ClientCloseReceipt {
            self.shared.close_receipt(|| {
                let outcome = match &self.handle {
                    AsyncHandle::Native(h) => h.close_outcome_snapshot(),
                    AsyncHandle::Worker(h) => h.close_outcome_snapshot(),
                };
                (self.resource_release_snapshot(), outcome)
            })
        }
        pub fn resource_release_snapshot(&self) -> ResourceReleaseSnapshot {
            match &self.handle {
                AsyncHandle::Native(h) => h.resource_release_snapshot(),
                AsyncHandle::Worker(h) => h.resource_release_snapshot(),
            }
        }
        pub fn snapshot(&self) -> ClientSnapshot {
            self.shared.record_close(&self.resource_release_snapshot());
            self.shared.snapshot()
        }
        pub fn request_close(&self, shutdown: bool) {
            let policy = self.shared.request_close(shutdown);
            match &self.handle {
                AsyncHandle::Native(h) => h.request_close(policy),
                AsyncHandle::Worker(h) => h.request_close(policy),
            }
        }
        pub async fn close(&self, shutdown: bool) -> WorkflowResult<()> {
            let _join = match &self.handle {
                AsyncHandle::Native(h) => h.begin_close_join()?,
                AsyncHandle::Worker(h) => h.begin_close_join()?,
            };
            let policy = self.shared.request_close(shutdown);
            let result = match &self.handle {
                AsyncHandle::Native(h) => {
                    h.request_close(policy);
                    h.close(policy).await
                }
                AsyncHandle::Worker(h) => {
                    h.request_close(policy);
                    h.close(policy).await
                }
            };
            self.shared.record_close(&self.resource_release_snapshot());
            result?;
            if shutdown && !policy {
                return Err(DriverError::new(
                    ErrorKind::Shutdown,
                    "cannot strengthen first close policy",
                )
                .into());
            }
            Ok(())
        }
        pub async fn try_invoke(
            &self,
            request: CatalogRequest,
            stop: &CancellationFlag,
        ) -> WorkflowResult<CatalogReply> {
            self.call(request, None, stop, None, CallPolicy::Normal)
                .await?
                .accepted(None, stop)
        }
        /// Blocking access is explicit and Worker-only. No sync-over-native bridge.
        pub fn invoke_blocking(
            &self,
            request: CatalogRequest,
            stop: &CancellationFlag,
        ) -> WorkflowResult<CatalogReply> {
            cancellation::check(false)?;
            let AsyncHandle::Worker(h) = &self.handle else {
                return Err(DriverError::new(
                    ErrorKind::UnsupportedExecutionMode,
                    "blocking access requires Worker",
                )
                .into());
            };
            let mut permit = self.shared.admit(&request, None, false, None)?;
            permit.check_ambient = true;
            if let Err(failure) = permit.provider_starting() {
                return local(permit, failure, stop).accepted(None, stop);
            }
            let _join = match h.begin_close_join() {
                Ok(join) => join,
                Err(failure) => return local(permit, failure.into(), stop).accepted(None, stop),
            };
            let job =
                match h.start_invoke_blocking_with_deadline(request.clone(), stop.clone(), None) {
                    Ok(job) => job,
                    Err(failure) => {
                        return local(permit, failure.into(), stop).accepted(None, stop)
                    }
                };
            {
                let mut d = self.shared.lock();
                d.pending = Some(crate::state::Pending {
                    receipt: job.receipt(),
                    operation: request.operation(),
                    role: permit.role,
                    before: permit.before,
                    owner: permit.owner,
                    call: permit.call,
                    draining: false,
                    abandoned: false,
                });
            }
            let receipt = job.terminal_sync();
            let observer_failure = receipt.as_ref().err().cloned();
            let receipt = match receipt {
                Err(failure) => job.receipt().try_terminal().ok_or(failure),
                Ok(receipt) => Ok(receipt),
            };
            let mut outcome = worker_outcome(permit, receipt, stop);
            if let Some(failure) = observer_failure {
                if let Some(primary) = &mut outcome.failure {
                    primary.record_observation_failure(failure);
                } else {
                    outcome.failure = Some(failure.into());
                }
            }
            outcome.accepted(None, stop)
        }
        pub(crate) async fn call(
            &self,
            mut request: CatalogRequest,
            owner: Option<u64>,
            stop: &CancellationFlag,
            budget: Option<&Arc<Budget>>,
            policy: CallPolicy<'_>,
        ) -> WorkflowResult<Outcome> {
            let (retirement, sub_owner, dependencies) = policy.parts();
            let mut permit = self.shared.admit(&request, owner, retirement, sub_owner)?;
            permit.dependencies = dependencies.to_vec();
            let prepared = (|| {
                if let Some(budget) = budget {
                    budget.check_admission(&request, stop)?;
                    if !matches!(self.handle, AsyncHandle::Worker(_)) {
                        request = budget.readiness(request.clone())?;
                    }
                }
                if stop.is_cancelled() {
                    return Err(DriverError::new(
                        ErrorKind::CancelledBeforeDispatch,
                        "caller stopped before admission",
                    )
                    .into());
                }
                permit.provider_starting()
            })();
            if let Err(failure) = prepared {
                return Ok(local(permit, failure, stop));
            }
            let (future, join): (
                Pin<Box<dyn Future<Output = Raw> + Send + '_>>,
                Option<instrument_runtime::CloseJoinGuard>,
            ) = match (
                &self.handle,
                budget.filter(|b| b.scope_limit(&request).is_some()),
            ) {
                (AsyncHandle::Native(h), Some(scope_budget)) => {
                    let ticket = match scope_budget.deadline(&request) {
                        Ok(ticket) => ticket,
                        Err(failure) => return Ok(local(permit, failure, stop)),
                    };
                    let future = StopScoped {
                        future: Some(Box::pin(h.try_scope_before(request.clone(), ticket))),
                        stop: stop.clone(),
                    };
                    (
                        Box::pin(async move { Raw::Scope(future.await, h.recovery_required()) }),
                        None,
                    )
                }
                (AsyncHandle::Native(h), None) => {
                    let future = StopScoped {
                        future: Some(h.invoke_async(request.clone())),
                        stop: stop.clone(),
                    };
                    (
                        Box::pin(async move { Raw::Opaque(future.await, h.recovery_required()) }),
                        None,
                    )
                }
                (AsyncHandle::Worker(h), _) => {
                    let join = match h.begin_close_join() {
                        Ok(join) => join,
                        Err(failure) => return Ok(local(permit, failure.into(), stop)),
                    };
                    let deadline = match budget.map(|b| b.deadline(&request)).transpose() {
                        Ok(deadline) => deadline
                            .map(|deadline| deadline.with_admission(Arc::new(permit.admission()))),
                        Err(failure) => return Ok(local(permit, failure, stop)),
                    };
                    let job =
                        match h.start_invoke_with_deadline(request.clone(), stop.clone(), deadline)
                        {
                            Ok(job) => job,
                            Err(failure) => return Ok(local(permit, failure.into(), stop)),
                        };
                    {
                        let mut d = self.shared.lock();
                        d.pending = Some(crate::state::Pending {
                            receipt: job.receipt(),
                            operation: request.operation(),
                            role: permit.role,
                            before: permit.before,
                            owner: permit.owner,
                            call: permit.call,
                            draining: false,
                            abandoned: false,
                        });
                    }
                    (
                        Box::pin(async move { Raw::Worker(job.terminal().await) }),
                        Some(join),
                    )
                }
            };
            OwnedCall {
                future: Some(future),
                permit: Some(permit),
                request,
                stop: stop.clone(),
                _join: join,
            }
            .await
        }
        /// Observe an abandoned Worker call to actual terminal. This cannot
        /// remove the quarantine created by abandonment or publish its late value.
        pub async fn drain_pending(&self) -> WorkflowResult<Option<DispatchReceipt>> {
            let pending = {
                let mut d = self.shared.lock();
                if d.pending
                    .as_ref()
                    .is_some_and(|p| !p.abandoned || p.draining)
                {
                    return Err(err(
                        WorkflowErrorCode::Busy,
                        "another caller is draining the retained receipt",
                    ));
                }
                d.pending.as_mut().map(|p| {
                    p.draining = true;
                    (
                        p.receipt.clone(),
                        p.operation,
                        p.role,
                        p.before,
                        p.owner,
                        p.call,
                    )
                })
            };
            let Some((receipt, operation, role, before, owner, call)) = pending else {
                return Ok(None);
            };
            let _drain = DrainClaim {
                shared: self.shared.clone(),
                call,
            };
            let terminal = receipt.terminal().await?;
            let permit = Permit {
                shared: self.shared.clone(),
                owner,
                role,
                before,
                operation,
                call,
                retirement: false,
                sub_owner: None,
                dependencies: Vec::new(),
                check_ambient: false,
                scope_transition: None,
                finished: false,
            };
            let outcome = worker_outcome(permit, Ok(terminal), &CancellationFlag::default());
            Ok(Some(outcome.receipt.clone()))
        }
    }
    struct DrainClaim {
        shared: Arc<Shared>,
        call: u64,
    }
    impl Drop for DrainClaim {
        fn drop(&mut self) {
            let mut d = self.shared.lock();
            if let Some(pending) = d.pending.as_mut().filter(|p| p.call == self.call) {
                pending.draining = false;
            }
        }
    }
    impl AsyncCatalogExecutor for AsyncDeviceClient {
        fn invoke_async(&self, request: CatalogRequest) -> DriverFuture<'_, CatalogReply> {
            Box::pin(async move {
                self.try_invoke(request, &CancellationFlag::default())
                    .await
                    .map_err(WorkflowError::into_driver)
            })
        }
    }
    struct StopScoped<'a, T> {
        future: Option<DriverFuture<'a, T>>,
        stop: CancellationFlag,
    }
    impl<T> Future for StopScoped<'_, T> {
        type Output = instrument_api::Result<T>;
        fn poll(mut self: Pin<&mut Self>, cx: &mut Context<'_>) -> Poll<Self::Output> {
            let flag = self.stop.clone();
            let _scope = cancellation::Scope::enter(Arc::new(move || flag.is_cancelled()));
            self.future.as_mut().unwrap().as_mut().poll(cx)
        }
    }
    impl<T> Drop for StopScoped<'_, T> {
        fn drop(&mut self) {
            let flag = self.stop.clone();
            let _scope = cancellation::Scope::enter(Arc::new(move || flag.is_cancelled()));
            drop(self.future.take());
        }
    }
    enum Raw {
        Scope(instrument_api::Result<ScopeDispatch>, bool),
        Opaque(instrument_api::Result<CatalogReply>, bool),
        Worker(instrument_api::Result<WorkerInvocationReceipt<CatalogReply>>),
    }
    struct OwnedCall<'a> {
        future: Option<Pin<Box<dyn Future<Output = Raw> + Send + 'a>>>,
        permit: Option<Permit>,
        request: CatalogRequest,
        stop: CancellationFlag,
        _join: Option<instrument_runtime::CloseJoinGuard>,
    }
    impl Future for OwnedCall<'_> {
        type Output = WorkflowResult<Outcome>;
        fn poll(mut self: Pin<&mut Self>, cx: &mut Context<'_>) -> Poll<Self::Output> {
            let raw = match host_call(|| self.future.as_mut().unwrap().as_mut().poll(cx)) {
                Ok(Poll::Pending) => return Poll::Pending,
                Ok(Poll::Ready(raw)) => raw,
                Err(failure) => Raw::Opaque(Err(failure.into_driver()), true),
            };
            let drop_failure = host_call(|| drop(self.future.take())).err();
            let permit = self.permit.take().unwrap();
            let outcome = if let Some(failure) = drop_failure {
                opaque(
                    permit,
                    self.request.clone(),
                    Err(failure.into_driver()),
                    Some(true),
                    &self.stop,
                )
            } else {
                match raw {
                    Raw::Opaque(result, recovery) => opaque(
                        permit,
                        self.request.clone(),
                        result,
                        Some(recovery),
                        &self.stop,
                    ),
                    Raw::Scope(result, recovery) => scope_outcome(
                        permit,
                        self.request.clone(),
                        result,
                        Some(recovery),
                        &self.stop,
                    ),
                    Raw::Worker(result) => worker_outcome(permit, result, &self.stop),
                }
            };
            Poll::Ready(Ok(outcome))
        }
    }
    impl Drop for OwnedCall<'_> {
        fn drop(&mut self) {
            // Destroy actual SDK future (and request Worker stop) BEFORE frontend
            // permit Drop. The retained Worker receipt remains in shared metadata.
            let _failure = host_call(|| drop(self.future.take()));
            drop(self.permit.take());
        }
    }
    fn worker_outcome(
        mut permit: Permit,
        result: instrument_api::Result<WorkerInvocationReceipt<CatalogReply>>,
        stop: &CancellationFlag,
    ) -> Outcome {
        let terminal = match result {
            Ok(terminal) => terminal,
            Err(failure) => {
                // A failed waiter does not prove the actor terminal. Keep its pending
                // receipt, active claim and quarantine until drain_pending or close.
                let receipt = DispatchReceipt {
                    operation: permit.operation,
                    disposition: DispatchDisposition::UncertainAfterDispatch,
                    value_validated: false,
                    provider_terminal: false,
                    runtime_recovery_required: Some(true),
                    caller_cancellation: stop.is_cancelled(),
                    runtime_generation: None,
                    job_id: None,
                    runtime_admission_attempted: None,
                    backend_started: None,
                    driver_reported_cancelled_before_dispatch: None,
                    deadline_before_dispatch: false,
                    actual_request: None,
                };
                return Outcome {
                    value: None,
                    failure: Some(failure.into()),
                    receipt,
                    permit,
                };
            }
        };
        let receipt = DispatchReceipt {
            operation: permit.operation,
            disposition: if terminal.result.is_ok() {
                DispatchDisposition::Completed
            } else if !terminal.backend_started
                || terminal.driver_reported_cancelled_before_dispatch
            {
                DispatchDisposition::NeverDispatched
            } else {
                DispatchDisposition::UncertainAfterDispatch
            },
            value_validated: terminal.value_validated,
            provider_terminal: terminal.provider_terminal,
            runtime_recovery_required: Some(terminal.recovery_required),
            caller_cancellation: terminal.caller_cancellation,
            runtime_generation: Some(terminal.generation),
            job_id: Some(terminal.job_id),
            runtime_admission_attempted: Some(terminal.runtime_admission_attempted),
            backend_started: Some(terminal.backend_started),
            driver_reported_cancelled_before_dispatch: Some(
                terminal.driver_reported_cancelled_before_dispatch,
            ),
            deadline_before_dispatch: terminal.deadline_before_dispatch,
            actual_request: terminal.actual_request,
        };
        let pending = {
            let mut d = permit.shared.lock();
            if d.pending.as_ref().is_some_and(|p| p.call == permit.call) {
                d.pending.take()
            } else {
                None
            }
        };
        drop(pending);
        permit.finish(receipt.clone(), terminal.result.as_ref().ok());
        let denied = terminal.admission_refused_before_dispatch;
        let deadline = terminal.deadline_before_dispatch;
        let (value, mut failure): (Option<CatalogReply>, Option<WorkflowError>) = match terminal
            .result
        {
            Ok(value) => (Some(value), None),
            Err(failure) => (
                None,
                Some(WorkflowError::from(failure).with_caller_stop(terminal.caller_cancellation)),
            ),
        };
        if deadline {
            if let Some(failure) = &mut failure {
                failure.code = WorkflowErrorCode::Deadline;
            }
        }
        if denied {
            if let Some(failure) = &mut failure {
                failure.code = WorkflowErrorCode::PrerequisiteRevoked;
            }
        }
        if let Some(observation) = terminal.observation_failure {
            let host = failure.get_or_insert_with(|| WorkflowError::new(WorkflowErrorCode::Incomplete,
                "Host authority cleanup failed after the actual provider outcome; publication is refused.").with_caller_stop(terminal.caller_cancellation));
            host.record_observation_failure(observation);
        }
        Outcome {
            value,
            failure,
            receipt,
            permit,
        }
    }
    struct Contained<'a, T> {
        future: Option<WorkflowFuture<'a, T>>,
    }
    impl<T> Future for Contained<'_, T> {
        type Output = WorkflowResult<T>;
        fn poll(mut self: Pin<&mut Self>, cx: &mut Context<'_>) -> Poll<Self::Output> {
            let result = match host_call(|| self.future.as_mut().unwrap().as_mut().poll(cx)) {
                Ok(Poll::Pending) => return Poll::Pending,
                Ok(Poll::Ready(result)) => result,
                Err(failure) => Err(failure),
            };
            let failure = host_call(|| drop(self.future.take())).err();
            Poll::Ready(failure.map_or(result, Err))
        }
    }
    impl<T> Drop for Contained<'_, T> {
        fn drop(&mut self) {
            let _failure = host_call(|| drop(self.future.take()));
        }
    }
    pub(crate) async fn contain_future<T>(future: WorkflowFuture<'_, T>) -> WorkflowResult<T> {
        Contained {
            future: Some(future),
        }
        .await
    }
}
#[cfg(feature = "async")]
pub(crate) use asynchronous::contain_future;
#[cfg(feature = "async")]
pub use asynchronous::AsyncDeviceClient;
