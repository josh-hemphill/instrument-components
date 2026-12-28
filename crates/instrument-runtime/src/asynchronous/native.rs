use super::*;
use std::ops::{Deref, DerefMut};
use tokio::sync::{Mutex as AsyncMutex, MutexGuard as AsyncGuard};

tokio::task_local! { static NATIVE_ACTIVE: Vec<usize>; }
// Release evidence outlives a Resource moved out of its backend slot. A task
// disappearing is not evidence that host accesses or resource close have ended.
struct ReleaseState {
    started: bool,
    result: Option<Result<()>>,
    leases: usize,
    interrupted: bool,
    releasing_thread: Option<std::thread::ThreadId>,
}
struct ReleaseEvidence {
    control: Arc<Control>,
    state: Mutex<ReleaseState>,
}
impl ReleaseEvidence {
    fn new(control: Arc<Control>) -> Arc<Self> {
        Arc::new(Self {
            control,
            state: Mutex::new(ReleaseState {
                started: false,
                result: None,
                leases: 0,
                interrupted: false,
                releasing_thread: None,
            }),
        })
    }
    fn acquired(&self) {
        self.state.lock().unwrap_or_else(|p| p.into_inner()).leases += 1;
    }
    fn relinquished(&self) {
        let mut state = self.state.lock().unwrap_or_else(|p| p.into_inner());
        state.leases = state.leases.checked_sub(1).expect("balanced native lease");
        let terminal = self.terminal_result(&state);
        drop(state);
        if let Some(result) = terminal {
            self.control.finish_close(result);
        }
    }
    fn interrupted(&self) {
        let mut state = self.state.lock().unwrap_or_else(|p| p.into_inner());
        state.interrupted = true;
        let terminal = self.terminal_result(&state);
        drop(state);
        if let Some(result) = terminal {
            self.control.finish_close(result);
        }
    }
    fn record(&self, result: Result<()>) {
        let mut state = self.state.lock().unwrap_or_else(|p| p.into_inner());
        state.releasing_thread = None;
        state.result = Some(result);
        let terminal = self.terminal_result(&state);
        drop(state);
        if let Some(result) = terminal {
            self.control.finish_close(result);
        }
    }
    fn terminal_result(&self, state: &ReleaseState) -> Option<Result<()>> {
        if state.interrupted && state.leases == 0 {
            if let Some(released) = &state.result {
                let detail = released
                    .as_ref()
                    .err()
                    .map(|failure| format!("; resource release failed: {failure}"))
                    .unwrap_or_default();
                return Some(Err(error(
                    ErrorKind::SessionClosed,
                    format!("executor interrupted close; protocol shutdown unverified{detail}"),
                )));
            }
        }
        None
    }
}
struct Resource(Option<Box<dyn AsyncDeviceBackend>>, Arc<ReleaseEvidence>);
impl Resource {
    fn release(&mut self) -> Result<()> {
        let Some(backend) = self.0.take() else {
            return self
                .1
                .state
                .lock()
                .unwrap_or_else(|p| p.into_inner())
                .result
                .clone()
                .unwrap_or(Ok(()));
        };
        {
            let mut state = self.1.state.lock().unwrap_or_else(|p| p.into_inner());
            assert!(!state.started, "native resource released exactly once");
            state.started = true;
            state.releasing_thread = Some(std::thread::current().id());
        }
        // Includes backend destruction: callbacks may run from close OR Drop,
        // including fallback outside Tokio/TLS teardown. Per-session thread
        // evidence has no TLS destructor and rejects same-thread reentry.
        // No handoff/state lock is held during callbacks.
        let _context = invocation::enter(&self.1.control.owner);
        let result = release_backend(backend, |backend| backend.close());
        self.1.record(result.clone());
        result
    }
}
impl Drop for Resource {
    fn drop(&mut self) {
        let _ = self.release();
    }
}
struct NativeInner {
    control: Arc<Control>,
    release_evidence: Arc<ReleaseEvidence>,
    backend: AsyncMutex<Option<Resource>>,
    // Sole-resource extraction is short and callback-free. Unlock may invoke
    // Wakers, so it occurs outside handoff, followed by an abort recheck.
    handoff: Mutex<()>,
    #[cfg(test)]
    before_unlock: Mutex<Option<Box<dyn FnOnce() + Send>>>,
    abort: AtomicBool,
    operations: BTreeSet<Operation>,
    evidence: MatchEvidence,
}
struct Lease<'a> {
    inner: &'a NativeInner,
    slot: Option<AsyncGuard<'a, Option<Resource>>>,
    dirty: bool,
    counted: bool,
    progress: Option<instrument_api::cancellation::DispatchProgress>,
}
impl Deref for Lease<'_> {
    type Target = Option<Resource>;
    fn deref(&self) -> &Self::Target {
        self.slot.as_ref().unwrap()
    }
}
impl DerefMut for Lease<'_> {
    fn deref_mut(&mut self) -> &mut Self::Target {
        self.slot.as_mut().unwrap()
    }
}
struct LeaseCount<'a> {
    evidence: &'a ReleaseEvidence,
    counted: bool,
}
impl Drop for LeaseCount<'_> {
    fn drop(&mut self) {
        if self.counted {
            self.evidence.relinquished();
        }
    }
}
impl Drop for Lease<'_> {
    fn drop(&mut self) {
        let _count = LeaseCount {
            evidence: &self.inner.release_evidence,
            counted: self.counted,
        };
        if self.dirty
            && !self
                .progress
                .as_ref()
                .is_some_and(|p| p.verified_admission_only())
        {
            self.inner.control.recovery.store(true, Ordering::Release);
        }
        let interrupted_resource = {
            let _handoff = self.inner.handoff.lock().unwrap_or_else(|p| p.into_inner());
            let resource = if self.inner.abort.load(Ordering::Acquire) {
                self.slot.as_mut().and_then(|slot| slot.take())
            } else {
                None
            };
            #[cfg(test)]
            if let Some(hook) = self.inner.before_unlock.lock().unwrap().take() {
                hook();
            }
            self.inner.control.active.store(false, Ordering::Release);
            resource
        };
        if contain_cleanup_panic(|| drop(self.slot.take())) {
            self.inner.control.recovery.store(true, Ordering::Release);
        } // may wake arbitrary waiter code: no handoff lock
        if self.inner.abort.load(Ordering::Acquire) {
            self.inner.interrupt_close();
        }
        if let Some(mut resource) = interrupted_resource {
            let _ = resource.release();
        }
    }
}

// A fair Tokio mutex can grant its permit to a dormant lock future BEFORE
// that future constructs a Lease. Dropping that waiter must release the permit
// before retrying interrupted cleanup, otherwise no Lease Drop will do it.
struct Waiting<'a, F> {
    inner: &'a NativeInner,
    future: Option<std::pin::Pin<Box<F>>>,
    acquired: bool,
}
impl<'a, F: std::future::Future<Output = AsyncGuard<'a, Option<Resource>>>> std::future::Future
    for Waiting<'a, F>
{
    type Output = (AsyncGuard<'a, Option<Resource>>, bool);
    fn poll(
        self: std::pin::Pin<&mut Self>,
        cx: &mut std::task::Context<'_>,
    ) -> std::task::Poll<Self::Output> {
        let this = self.get_mut();
        let waker = protected_waker(cx.waker());
        let mut context = std::task::Context::from_waker(&waker);
        match this.future.as_mut().unwrap().as_mut().poll(&mut context) {
            std::task::Poll::Ready(guard) => {
                let counted = guard.is_some();
                if counted {
                    this.inner.release_evidence.acquired();
                }
                this.acquired = true;
                drop(this.future.take());
                std::task::Poll::Ready((guard, counted))
            }
            std::task::Poll::Pending => std::task::Poll::Pending,
        }
    }
}
impl<F> Drop for Waiting<'_, F> {
    fn drop(&mut self) {
        if contain_cleanup_panic(|| drop(self.future.take())) {
            self.inner.control.recovery.store(true, Ordering::Release);
        } // relinquish any granted/queued permit FIRST
        self.inner.control.waiting.fetch_sub(1, Ordering::AcqRel);
        if !self.acquired && self.inner.abort.load(Ordering::Acquire) {
            self.inner.interrupt_close();
        }
    }
}

impl NativeInner {
    fn id(&self) -> usize {
        self as *const _ as usize
    }
    fn reentry(&self) -> Result<()> {
        invocation::reject(&self.control.owner)?;
        if self
            .release_evidence
            .state
            .lock()
            .unwrap_or_else(|p| p.into_inner())
            .releasing_thread
            .is_some_and(|thread| thread == std::thread::current().id())
            || NATIVE_ACTIVE
                .try_with(|ids| ids.contains(&self.id()))
                .unwrap_or(false)
        {
            Err(error(
                ErrorKind::DriverContractViolation,
                "backend reentered its async handle",
            ))
        } else {
            Ok(())
        }
    }
    async fn lease(&self) -> Lease<'_> {
        self.control.waiting.fetch_add(1, Ordering::AcqRel);
        let (slot, counted) = Waiting {
            inner: self,
            future: Some(Box::pin(self.backend.lock())),
            acquired: false,
        }
        .await;
        Lease {
            inner: self,
            slot: Some(slot),
            dirty: false,
            counted,
            progress: None,
        }
    }
    fn interrupt_close(&self) {
        let (slot, resource) = {
            let _handoff = self.handoff.lock().unwrap_or_else(|p| p.into_inner());
            self.abort.store(true, Ordering::Release);
            match self.backend.try_lock() {
                Ok(mut slot) => {
                    let resource = slot.take();
                    (Some(slot), resource)
                }
                Err(_) => (None, None),
            }
        };
        if contain_cleanup_panic(|| drop(slot)) {
            self.control.recovery.store(true, Ordering::Release);
        } // Tokio unlock may synchronously invoke arbitrary Wakers.
          // An empty slot may have a detached Resource still doing shutdown.
          // Only shared release evidence can establish terminal close.
        self.release_evidence.interrupted();
        if let Some(mut resource) = resource {
            let _ = resource.release();
        }
    }
}
struct CloseOwner {
    inner: Arc<NativeInner>,
    done: bool,
}
impl Drop for CloseOwner {
    fn drop(&mut self) {
        if !self.done {
            self.inner.interrupt_close();
        }
    }
}

/// Native async-only handle. Tokio must remain alive for asynchronous operations and
/// close. Dropped operations quarantine before unlock; close waiters do not own cleanup.
#[derive(Clone)]
pub struct NativeDeviceHandle {
    inner: Arc<NativeInner>,
}
impl DriverRegistry {
    pub async fn open_native(
        &self,
        candidate: &Candidate,
        selection: &Selection,
        required: &BTreeSet<Operation>,
        ownership: ConnectionOwnership,
    ) -> Result<NativeDeviceHandle> {
        let evidence = self.select(candidate, selection)?;
        let registration = &self.registrations[&evidence.driver_id];
        if !registration.modes.contains(&ExecutionMode::NativeAsync) {
            return Err(error(
                ErrorKind::UnsupportedExecutionMode,
                "native async unavailable",
            ));
        }
        if !required.is_subset(&registration.descriptor.operations) {
            return Err(error(
                ErrorKind::UnsupportedOperation,
                "required operation outside envelope",
            ));
        }
        let context = OpenContext {
            candidate,
            ownership,
            required,
        };
        let control = Arc::new(Control::new());
        let release_evidence = ReleaseEvidence::new(control.clone());
        let opened = invocation::scope(&control.owner, async {
            let future = catch_provider_panic(
                || registration.factory.open_native(&context),
                "native factory creation panicked",
            )?;
            Ok(crate::release::provider_completion(future, "native factory open panicked").await)
        })
        .await?;
        let mut resource = match opened.result {
            Ok(backend) => Resource(Some(backend), release_evidence.clone()),
            Err(mut primary) => {
                if let Err(destruction) = opened.destruction {
                    primary = error(
                        ErrorKind::DriverContractViolation,
                        format!("{primary}; {destruction}"),
                    );
                }
                return Err(primary);
            }
        };
        if let Err(mut destruction) = opened.destruction {
            if let Err(cleanup) = resource.release() {
                destruction
                    .message
                    .push_str(&format!("; cleanup: {cleanup}"));
            }
            return Err(destruction);
        }
        let backend = resource.0.as_deref_mut().unwrap();
        let validation = catch_provider_panic(
            || {
                let _context = invocation::enter(&control.owner);
                let operations = backend.operations();
                validate_support(
                    &operations,
                    &registration.descriptor.operations,
                    required,
                    |o| match o {
                        Operation::Catalog(_) => backend.catalog().is_some(),
                        Operation::MeasureVoltageDc => backend.dmm().is_some(),
                        Operation::SetVoltage
                        | Operation::ReadVoltage
                        | Operation::OutputEnable => backend.psu().is_some(),
                        Operation::RemoteSense => backend.remote_sense().is_some(),
                        Operation::Reset => backend.reset().is_some(),
                        Operation::Shutdown => backend.shutdown().is_some(),
                    },
                )?;
                Ok(operations)
            },
            "native capability validation panicked",
        )
        .and_then(|value| value);
        let operations = match validation {
            Ok(operations) => operations,
            Err(mut failure) => {
                if let Err(cleanup) = resource.release() {
                    failure.message.push_str(&format!("; cleanup: {cleanup}"));
                }
                return Err(failure);
            }
        };
        Ok(NativeDeviceHandle {
            inner: Arc::new(NativeInner {
                control,
                release_evidence,
                backend: AsyncMutex::new(Some(resource)),
                handoff: Mutex::new(()),
                #[cfg(test)]
                before_unlock: Mutex::new(None),
                abort: AtomicBool::new(false),
                operations,
                evidence,
            }),
        })
    }
}
impl NativeDeviceHandle {
    pub fn begin_close_join(&self) -> Result<CloseJoinGuard> {
        self.inner.reentry()?;
        Ok(CloseJoinGuard {
            _wait: invocation::begin_wait(&self.inner.control.owner)?,
        })
    }
    /// Read-only actual release evidence. A terminal failure never certifies
    /// resource release. This is host lifecycle evidence, not electrical safety.
    pub fn close_outcome_snapshot(&self) -> Option<Result<()>> {
        self.inner.control.close_outcome_snapshot()
    }
    pub fn resource_release_snapshot(&self) -> ResourceReleaseSnapshot {
        let state = self
            .inner
            .release_evidence
            .state
            .lock()
            .unwrap_or_else(|p| p.into_inner());
        let terminal = state.result.is_some() && state.leases == 0;
        ResourceReleaseSnapshot {
            attempt_started: state.started,
            resource_terminal: terminal,
            release_result: if terminal { state.result.clone() } else { None },
            interrupted: state.interrupted,
        }
    }

    pub fn evidence(&self) -> &MatchEvidence {
        &self.inner.evidence
    }
    pub fn operations(&self) -> &BTreeSet<Operation> {
        &self.inner.operations
    }
    pub fn recovery_required(&self) -> bool {
        self.inner.control.recovery.load(Ordering::Acquire)
    }
    pub fn closing_requested(&self) -> bool {
        self.inner.control.lifecycle.load(Ordering::Acquire) != 0
    }
    pub fn pending_operations(&self) -> usize {
        self.inner.control.waiting.load(Ordering::Acquire)
    }
    async fn run<T: Send>(
        &self,
        operation: Operation,
        action: impl for<'a> FnOnce(&'a mut dyn AsyncDeviceBackend) -> DriverFuture<'a, T>,
    ) -> Result<T> {
        self.inner.reentry()?;
        self.inner.control.check()?;
        let _wait = invocation::begin_wait(&self.inner.control.owner)?;
        let mut lease = self.inner.lease().await;
        self.inner.control.check()?;
        if self.recovery_required() && !crate::explicit_recovery(operation) {
            return Err(error(ErrorKind::SessionNeedsRecovery, "recovery required"));
        }
        if !self.operations().contains(&operation) {
            return Err(error(
                ErrorKind::UnsupportedOperation,
                "operation unavailable",
            ));
        }
        lease.dirty = true;
        self.inner.control.active.store(true, Ordering::Release);
        let mut active = NATIVE_ACTIVE.try_with(Clone::clone).unwrap_or_default();
        active.push(self.inner.id());
        let result = NATIVE_ACTIVE
            .scope(
                active,
                invocation::scope(
                    &self.inner.control.owner,
                    checked_future(
                        async {
                            let verified_protocol = lease
                                .as_mut()
                                .unwrap()
                                .0
                                .as_deref()
                                .unwrap()
                                .provides_dispatch_progress();
                            let progress =
                                instrument_api::cancellation::DispatchProgress::for_backend(
                                    verified_protocol,
                                );
                            lease.progress = Some(progress.clone());
                            instrument_api::cancellation::with_progress(progress, async {
                                action(lease.as_mut().unwrap().0.as_deref_mut().unwrap()).await
                            })
                            .await
                        },
                        "native provider invocation panicked",
                    ),
                ),
            )
            .await;
        if result
            .as_ref()
            .err()
            .is_some_and(|e| e.kind == ErrorKind::DriverContractViolation)
        {
            if let Some(progress) = &lease.progress {
                progress.invalidate_admission_proof();
            }
        }
        lease.dirty = result.as_ref().err().map(uncertain).unwrap_or(false);
        if result.is_ok() && crate::explicit_recovery(operation) {
            self.inner.control.recovery.store(false, Ordering::Release);
        }
        result
    }
    /// One bounded PollSingle. None proves expiry after obtaining the handle
    /// but before calling the catalog. Expiry at admission takes precedence
    /// over concurrent cancellation. Earlier cancellation returns
    /// CancelledBeforeDispatch. The caller must also check reply time.
    pub async fn try_poll_single_before(
        &self,
        deadline: InvocationDeadline,
    ) -> Result<Option<CatalogReply>> {
        self.try_scope_before(CatalogRequest::OscilloscopePollSingle, deadline)
            .await?
            .into_poll_result()
    }

    /// Native counterpart of [DeviceHandle::try_scope_before].
    pub async fn try_scope_before(
        &self,
        request: CatalogRequest,
        mut deadline: InvocationDeadline,
    ) -> Result<ScopeDispatch> {
        ScopeDispatch::check_request(&request)?;
        instrument_api::cancellation::check(false)?;
        self.run(Operation::Catalog(request.operation()), move |b| {
            Box::pin(async move {
                // The stop may have arrived while waiting for the handle.
                instrument_api::cancellation::check(false)?;
                let catalog = b.catalog().ok_or_else(|| {
                    error(
                        ErrorKind::DriverContractViolation,
                        "catalog accessor removed",
                    )
                })?;
                if let Some(refusal) = deadline.scope_refusal(&request)? {
                    return Ok(refusal);
                }
                let reply = checked_future(
                    catalog.invoke_async(request.clone()),
                    "native catalog future panicked",
                )
                .await?;
                reply.validate(&request)?;
                // A provider reply is not usable after a concurrent stop. Report
                // cancellation inside the lease so the session requires recovery.
                instrument_api::cancellation::check(true)?;
                Ok(ScopeDispatch::Reply(reply))
            })
        })
        .await
    }

    pub async fn measure_voltage_dc(&self, range: Option<f64>) -> Result<Measurement> {
        request_valid(Operation::MeasureVoltageDc, 0, range)?;
        self.run(Operation::MeasureVoltageDc, move |b| {
            Box::pin(async move {
                measurement(
                    checked_future(
                        b.dmm()
                            .ok_or_else(|| {
                                error(ErrorKind::DriverContractViolation, "DMM accessor removed")
                            })?
                            .measure_voltage_dc(range),
                        "native DMM future panicked",
                    )
                    .await?,
                )
            })
        })
        .await
    }
    pub async fn set_voltage(&self, channel: u32, volts: f64) -> Result<()> {
        request_valid(Operation::SetVoltage, channel, Some(volts))?;
        self.run(Operation::SetVoltage, move |b| {
            Box::pin(async move {
                checked_future(
                    b.psu()
                        .ok_or_else(|| {
                            error(ErrorKind::DriverContractViolation, "PSU accessor removed")
                        })?
                        .set_voltage(channel, volts),
                    "native set voltage future panicked",
                )
                .await
            })
        })
        .await
    }
    pub async fn read_voltage(&self, channel: u32) -> Result<Measurement> {
        channel_valid(channel)?;
        self.run(Operation::ReadVoltage, move |b| {
            Box::pin(async move {
                measurement(
                    checked_future(
                        b.psu()
                            .ok_or_else(|| {
                                error(ErrorKind::DriverContractViolation, "PSU accessor removed")
                            })?
                            .read_voltage(channel),
                        "native read voltage future panicked",
                    )
                    .await?,
                )
            })
        })
        .await
    }
    pub async fn output_enable(&self, channel: u32, enabled: bool) -> Result<()> {
        channel_valid(channel)?;
        self.run(Operation::OutputEnable, move |b| {
            Box::pin(async move {
                checked_future(
                    b.psu()
                        .ok_or_else(|| {
                            error(ErrorKind::DriverContractViolation, "PSU accessor removed")
                        })?
                        .output_enable(channel, enabled),
                    "native output enable future panicked",
                )
                .await
            })
        })
        .await
    }
    pub async fn reset(&self) -> Result<()> {
        self.run(Operation::Reset, |b| {
            Box::pin(async move {
                checked_future(
                    b.reset()
                        .ok_or_else(|| {
                            error(ErrorKind::DriverContractViolation, "reset accessor removed")
                        })?
                        .reset(),
                    "native reset future panicked",
                )
                .await
            })
        })
        .await
    }
    pub async fn set_sense_mode(&self, channel: u32, mode: SenseMode) -> Result<()> {
        channel_valid(channel)?;
        self.run(Operation::RemoteSense, move |b| {
            Box::pin(async move {
                checked_future(
                    b.remote_sense()
                        .ok_or_else(|| {
                            error(ErrorKind::DriverContractViolation, "sense accessor removed")
                        })?
                        .set_mode(channel, mode),
                    "native sense future panicked",
                )
                .await
            })
        })
        .await
    }
    pub async fn recover(&self) -> Result<()> {
        self.inner.reentry()?;
        self.inner.control.check()?;
        let _wait = invocation::begin_wait(&self.inner.control.owner)?;
        let mut lease = self.inner.lease().await;
        self.inner.control.check()?;
        if !self.recovery_required() {
            return Ok(());
        }
        lease.dirty = true;
        let mut active = NATIVE_ACTIVE.try_with(Clone::clone).unwrap_or_default();
        active.push(self.inner.id());
        NATIVE_ACTIVE
            .scope(
                active,
                invocation::scope(
                    &self.inner.control.owner,
                    checked_future(
                        async {
                            checked_future(
                                lease.as_mut().unwrap().0.as_deref_mut().unwrap().recover(),
                                "native recovery future panicked",
                            )
                            .await
                        },
                        "native recovery panicked",
                    ),
                ),
            )
            .await?;
        self.inner.control.recovery.store(false, Ordering::Release);
        lease.dirty = false;
        Ok(())
    }
    /// Fence new calls without invoking provider code or joining cleanup. Call
    /// close to start/join actual release; the first requested policy is retained.
    pub fn request_close(&self, require_shutdown: bool) {
        self.inner.control.request_close(require_shutdown);
    }
    pub async fn close(&self, require_shutdown: bool) -> Result<()> {
        self.inner.reentry()?;
        let _wait = invocation::begin_wait(&self.inner.control.owner)?;
        let runtime = tokio::runtime::Handle::try_current().map_err(|_| {
            error(
                ErrorKind::UnsupportedExecutionMode,
                "native close requires Tokio",
            )
        })?;
        if let Some(shutdown_policy) = self.inner.control.begin_close_policy(require_shutdown) {
            let ancestry = invocation::Snapshot::default();
            let owner = CloseOwner {
                inner: self.inner.clone(),
                done: false,
            };
            runtime.spawn(async move {
                let mut owner = owner;
                let mut lease = owner.inner.lease().await;
                let mut failures = Vec::new();
                let resource = lease.take();
                drop(lease); // detached Resource owns shutdown; no slot mutex through await/drop
                if let Some(mut resource) = resource {
                    let backend = resource.0.as_deref_mut().unwrap();
                    let mut active = NATIVE_ACTIVE.try_with(Clone::clone).unwrap_or_default();
                    active.push(owner.inner.id());
                    let protocol = NATIVE_ACTIVE
                        .scope(
                            active,
                            invocation::scope_with(
                                &owner.inner.control.owner,
                                ancestry,
                                checked_future(
                                    async {
                                        if shutdown_policy
                                            && !shutdown_supported(&owner.inner.operations)
                                        {
                                            failures.push("shutdown disabled".into());
                                        } else if shutdown_policy {
                                            let recovered = if owner
                                                .inner
                                                .control
                                                .recovery
                                                .load(Ordering::Acquire)
                                            {
                                                match checked_future(backend.recover(), "native close recovery future panicked").await {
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
                                                if !owner
                                                    .inner
                                                    .operations
                                                    .contains(&Operation::Shutdown)
                                                {
                                                    if let Err(e) = async {
                                                        checked_future(backend
                                                            .catalog()
                                                            .ok_or_else(|| {
                                                                error(
                                                        ErrorKind::DriverContractViolation,
                                                        "shutdown catalog removed",
                                                    )
                                                            })?
                                                            .invoke_async(CatalogRequest::Shutdown), "native shutdown catalog future panicked")
                                                            .await?
                                                            .into_unit()
                                                    }
                                                    .await
                                                    {
                                                        failures.push(e.to_string());
                                                    }
                                                } else {
                                                    match backend.shutdown() {
                                                        Some(shutdown) => {
                                                            if let Err(e) =
                                                                checked_future(shutdown.shutdown(), "native shutdown future panicked").await
                                                            {
                                                                failures.push(e.to_string());
                                                            }
                                                        }
                                                        None => failures.push(
                                                            "shutdown accessor removed".into(),
                                                        ),
                                                    }
                                                }
                                            }
                                        }
                                        Ok(())
                                    },
                                    "native protocol shutdown panicked",
                                ),
                            ),
                        )
                        .await;
                    if let Err(e) = protocol {
                        failures.push(e.to_string());
                    }
                    if let Err(e) = resource.release() {
                        failures.push(e.to_string());
                    }
                }
                owner.inner.control.finish_close(if failures.is_empty() {
                    Ok(())
                } else {
                    Err(error(ErrorKind::Shutdown, failures.join("; ")))
                });
                owner.done = true;
            });
        }
        self.inner.control.wait_close(require_shutdown).await
    }
}

impl instrument_api::catalog::AsyncCatalogExecutor for NativeDeviceHandle {
    fn invoke_async(&self, request: CatalogRequest) -> DriverFuture<'_, CatalogReply> {
        Box::pin(async move {
            request.validate()?;
            self.run(Operation::Catalog(request.operation()), move |b| {
                Box::pin(async move {
                    let reply = checked_future(
                        b.catalog()
                            .ok_or_else(|| {
                                error(
                                    ErrorKind::DriverContractViolation,
                                    "catalog accessor removed",
                                )
                            })?
                            .invoke_async(request.clone()),
                        "native catalog future panicked",
                    )
                    .await?;
                    reply.validate(&request)?;
                    Ok(reply)
                })
            })
            .await
        })
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::{future::Future, sync::mpsc};
    static INTERRUPTED_CLOSE_TEST_GATE: Mutex<()> = Mutex::new(());

    struct Backend(Arc<AtomicUsize>);
    impl AsyncDeviceBackend for Backend {
        fn operations(&self) -> BTreeSet<Operation> {
            BTreeSet::new()
        }
        fn close(&mut self) -> Result<()> {
            self.0.fetch_add(1, Ordering::SeqCst);
            Ok(())
        }
    }
    #[test]
    fn interrupted_close_waits_for_active_lease_resource_release() {
        let _serial = INTERRUPTED_CLOSE_TEST_GATE.lock().unwrap();
        let closes = Arc::new(AtomicUsize::new(0));
        let control = Arc::new(Control::new());
        let release_evidence = ReleaseEvidence::new(control.clone());
        let inner = Arc::new(NativeInner {
            control,
            release_evidence: release_evidence.clone(),
            backend: AsyncMutex::new(Some(Resource(
                Some(Box::new(Backend(closes.clone()))),
                release_evidence,
            ))),
            handoff: Mutex::new(()),
            #[cfg(test)]
            before_unlock: Mutex::new(None),
            abort: AtomicBool::new(false),
            operations: BTreeSet::new(),
            evidence: MatchEvidence {
                driver_id: "test.native".into(),
                preference: 0,
                rank: 0,
                explicit: true,
            },
        });
        assert!(inner.control.begin_close(false));
        inner.control.active.store(true, Ordering::Release);
        let slot = inner.backend.blocking_lock();
        inner.release_evidence.acquired();
        let lease = Lease {
            inner: &inner,
            slot: Some(slot),
            dirty: false,
            counted: true,
            progress: None,
        };
        inner.interrupt_close();
        assert_eq!(inner.control.lifecycle.load(Ordering::Acquire), 1);
        assert_eq!(closes.load(Ordering::SeqCst), 0);
        assert!(inner.control.active.load(Ordering::Acquire));
        drop(lease);
        assert_eq!(closes.load(Ordering::SeqCst), 1);
        assert_eq!(inner.control.lifecycle.load(Ordering::Acquire), 2);
        assert!(!inner.control.active.load(Ordering::Acquire));
        assert!(inner.backend.try_lock().unwrap().is_none());
    }

    #[test]
    fn interrupted_close_cannot_lose_cleanup_at_final_unlock() {
        let _serial = INTERRUPTED_CLOSE_TEST_GATE.lock().unwrap();
        let closes = Arc::new(AtomicUsize::new(0));
        let control = Arc::new(Control::new());
        let release_evidence = ReleaseEvidence::new(control.clone());
        let inner = Arc::new(NativeInner {
            control,
            release_evidence: release_evidence.clone(),
            backend: AsyncMutex::new(Some(Resource(
                Some(Box::new(Backend(closes.clone()))),
                release_evidence,
            ))),
            handoff: Mutex::new(()),
            #[cfg(test)]
            before_unlock: Mutex::new(None),
            abort: AtomicBool::new(false),
            operations: BTreeSet::new(),
            evidence: MatchEvidence {
                driver_id: "test.native".into(),
                preference: 0,
                rank: 0,
                explicit: true,
            },
        });
        let (checked, seen) = mpsc::channel();
        let (release, proceed) = mpsc::channel();
        *inner.before_unlock.lock().unwrap() = Some(Box::new(move || {
            checked.send(()).unwrap();
            proceed.recv().unwrap();
        }));
        let owned = inner.clone();
        let dropping = std::thread::spawn(move || {
            let slot = owned.backend.blocking_lock();
            owned.release_evidence.acquired();
            drop(Lease {
                inner: &owned,
                slot: Some(slot),
                dirty: false,
                counted: true,
                progress: None,
            });
        });
        seen.recv().unwrap();
        let (attempting, attempted) = mpsc::channel();
        let owned = inner.clone();
        let abort = std::thread::spawn(move || {
            attempting.send(()).unwrap();
            owned.interrupt_close();
        });
        attempted.recv().unwrap();
        release.send(()).unwrap();
        dropping.join().unwrap();
        abort.join().unwrap();
        assert!(inner.backend.try_lock().unwrap().is_none());
        assert_eq!(closes.load(Ordering::SeqCst), 1);
        assert_eq!(inner.control.lifecycle.load(Ordering::Acquire), 2);
    }
    fn handle(backend: Box<dyn AsyncDeviceBackend>) -> NativeDeviceHandle {
        let operations = backend.operations();
        let control = Arc::new(Control::new());
        let release_evidence = ReleaseEvidence::new(control.clone());
        NativeDeviceHandle {
            inner: Arc::new(NativeInner {
                control,
                release_evidence: release_evidence.clone(),
                backend: AsyncMutex::new(Some(Resource(Some(backend), release_evidence))),
                handoff: Mutex::new(()),
                #[cfg(test)]
                before_unlock: Mutex::new(None),
                abort: AtomicBool::new(false),
                operations,
                evidence: MatchEvidence {
                    driver_id: "test.native".into(),
                    preference: 0,
                    rank: 0,
                    explicit: true,
                },
            }),
        }
    }
    struct SuspendedShutdown {
        entered: Option<tokio::sync::oneshot::Sender<()>>,
        closes: Arc<AtomicUsize>,
    }
    impl instrument_api::AsyncSafeShutdown for SuspendedShutdown {
        fn shutdown(&mut self) -> DriverFuture<'_, ()> {
            Box::pin(async move {
                let _ = self.entered.take().unwrap().send(());
                std::future::pending().await
            })
        }
    }
    impl AsyncDeviceBackend for SuspendedShutdown {
        fn operations(&self) -> BTreeSet<Operation> {
            [Operation::Shutdown].into_iter().collect()
        }
        fn shutdown(&mut self) -> Option<&mut dyn instrument_api::AsyncSafeShutdown> {
            Some(self)
        }
        fn close(&mut self) -> Result<()> {
            self.closes.fetch_add(1, Ordering::SeqCst);
            Err(error(
                ErrorKind::Transport,
                "injected detached release failure",
            ))
        }
    }
    #[test]
    fn runtime_teardown_after_resource_detach_preserves_release_failure() {
        let runtime = tokio::runtime::Builder::new_current_thread()
            .build()
            .unwrap();
        let (entered, started) = tokio::sync::oneshot::channel();
        let closes = Arc::new(AtomicUsize::new(0));
        let handle = handle(Box::new(SuspendedShutdown {
            entered: Some(entered),
            closes: closes.clone(),
        }));
        let owned = handle.clone();
        runtime.block_on(async {
            tokio::spawn(async move {
                let _ = owned.close(true).await;
            });
            started.await.unwrap();
        });
        // Shutdown has started after lease.take, but no resource-only release.
        assert_eq!(closes.load(Ordering::SeqCst), 0);
        assert_eq!(handle.inner.control.lifecycle.load(Ordering::Acquire), 1);
        drop(runtime);
        assert_eq!(closes.load(Ordering::SeqCst), 1);
        assert_eq!(handle.inner.control.lifecycle.load(Ordering::Acquire), 2);
        let failure = handle.inner.control.wait_close_sync(true).unwrap_err();
        assert!(failure
            .message
            .contains("injected detached release failure"));
        let evidence = handle.inner.release_evidence.state.lock().unwrap();
        assert_eq!(evidence.leases, 0);
        assert!(evidence.result.as_ref().unwrap().is_err()); // terminal, release NOT proven
    }
    fn immediately_refused(future: impl std::future::Future<Output = Result<()>>) {
        let waker = std::task::Waker::noop();
        let mut context = std::task::Context::from_waker(waker);
        match std::pin::pin!(future).as_mut().poll(&mut context) {
            std::task::Poll::Ready(Err(failure)) => {
                assert_eq!(failure.kind, ErrorKind::DriverContractViolation)
            }
            _ => panic!("resource release callback must fail immediately"),
        }
    }
    struct ReentrantRelease {
        owner: Arc<Mutex<Option<std::sync::Weak<NativeInner>>>>,
        closes: Arc<AtomicUsize>,
    }
    impl AsyncDeviceBackend for ReentrantRelease {
        fn operations(&self) -> BTreeSet<Operation> {
            BTreeSet::new()
        }
        fn close(&mut self) -> Result<()> {
            self.closes.fetch_add(1, Ordering::SeqCst);
            let inner = self
                .owner
                .lock()
                .unwrap()
                .as_ref()
                .unwrap()
                .upgrade()
                .unwrap();
            assert!(
                inner.handoff.try_lock().is_ok(),
                "provider called under handoff"
            );
            let handle = NativeDeviceHandle { inner };
            immediately_refused(handle.close(false));
            immediately_refused(handle.recover());
            immediately_refused(handle.run(Operation::Reset, |_| Box::pin(async { Ok(()) })));
            Ok(())
        }
    }
    #[test]
    fn release_reentry_is_refused_normal_interrupted_and_detached_drop_outside_tokio() {
        for mode in 0..3 {
            let owner = Arc::new(Mutex::new(None));
            let closes = Arc::new(AtomicUsize::new(0));
            let handle = handle(Box::new(ReentrantRelease {
                owner: owner.clone(),
                closes: closes.clone(),
            }));
            *owner.lock().unwrap() = Some(Arc::downgrade(&handle.inner));
            match mode {
                0 => {
                    let runtime = tokio::runtime::Builder::new_current_thread()
                        .build()
                        .unwrap();
                    runtime.block_on(handle.close(false)).unwrap();
                }
                1 => {
                    handle.inner.interrupt_close();
                }
                _ => {
                    let resource = handle.inner.backend.blocking_lock().take().unwrap();
                    handle.inner.interrupt_close();
                    assert_eq!(handle.inner.control.lifecycle.load(Ordering::Acquire), 0);
                    drop(resource); // fallback with no Tokio task-local scope
                }
            }
            assert_eq!(closes.load(Ordering::SeqCst), 1);
            assert_eq!(handle.inner.control.lifecycle.load(Ordering::Acquire), 2);
        }
    }
    struct PanickingRelease {
        closes: Arc<AtomicUsize>,
        close_panic: bool,
        close_error: bool,
    }
    impl AsyncDeviceBackend for PanickingRelease {
        fn operations(&self) -> BTreeSet<Operation> {
            BTreeSet::new()
        }
        fn close(&mut self) -> Result<()> {
            self.closes.fetch_add(1, Ordering::SeqCst);
            assert!(!self.close_panic, "injected close panic");
            if self.close_error {
                Err(error(ErrorKind::Transport, "original close error"))
            } else {
                Ok(())
            }
        }
    }
    impl Drop for PanickingRelease {
        fn drop(&mut self) {
            panic!("injected destructor panic");
        }
    }
    #[test]
    fn close_and_destruction_panics_do_not_abort_or_erase_original_failure() {
        for (close_panic, close_error) in [(true, false), (false, true), (false, false)] {
            let closes = Arc::new(AtomicUsize::new(0));
            let handle = handle(Box::new(PanickingRelease {
                closes: closes.clone(),
                close_panic,
                close_error,
            }));
            handle.inner.interrupt_close();
            assert_eq!(closes.load(Ordering::SeqCst), 1);
            let snapshot = handle.resource_release_snapshot();
            assert!(snapshot.resource_terminal);
            let failure = snapshot.release_result.unwrap().unwrap_err();
            assert!(failure.message.contains("resource destruction panicked"));
            if close_panic {
                assert!(failure.message.contains("resource close panicked"));
            }
            if close_error {
                assert!(failure.message.contains("original close error"));
            }
        }
    }
    struct HostilePayload;
    impl Drop for HostilePayload {
        fn drop(&mut self) {
            panic!("foreign payload destructor must not run");
        }
    }
    struct PayloadPanic(Arc<AtomicUsize>);
    impl AsyncDeviceBackend for PayloadPanic {
        fn operations(&self) -> BTreeSet<Operation> {
            BTreeSet::new()
        }
        fn close(&mut self) -> Result<()> {
            self.0.fetch_add(1, Ordering::SeqCst);
            std::panic::panic_any(HostilePayload)
        }
    }
    #[test]
    fn foreign_panic_payload_cannot_strand_terminal_evidence() {
        let closes = Arc::new(AtomicUsize::new(0));
        let handle = handle(Box::new(PayloadPanic(closes.clone())));
        handle.inner.interrupt_close();
        assert!(handle.resource_release_snapshot().resource_terminal);
        assert!(handle
            .resource_release_snapshot()
            .release_result
            .unwrap()
            .is_err());
        assert_eq!(closes.load(Ordering::SeqCst), 1);
    }
    thread_local! { static TLS_RESOURCE: std::cell::RefCell<Option<Resource>> = const { std::cell::RefCell::new(None) }; }
    #[test]
    fn fallback_release_from_tls_destructor_has_reentry_guard() {
        let owner = Arc::new(Mutex::new(None));
        let closes = Arc::new(AtomicUsize::new(0));
        let handle = handle(Box::new(ReentrantRelease {
            owner: owner.clone(),
            closes: closes.clone(),
        }));
        *owner.lock().unwrap() = Some(Arc::downgrade(&handle.inner));
        let resource = handle.inner.backend.blocking_lock().take().unwrap();
        std::thread::spawn(move || {
            TLS_RESOURCE.with(|slot| *slot.borrow_mut() = Some(resource));
        })
        .join()
        .unwrap();
        assert_eq!(closes.load(Ordering::SeqCst), 1);
        assert!(handle.resource_release_snapshot().resource_terminal);
    }
    struct CloseWake {
        inner: std::sync::Weak<NativeInner>,
        count: AtomicUsize,
    }
    impl std::task::Wake for CloseWake {
        fn wake(self: Arc<Self>) {
            self.wake_by_ref();
        }
        fn wake_by_ref(self: &Arc<Self>) {
            let inner = self.inner.upgrade().unwrap();
            assert!(inner.control.close.try_lock().is_ok());
            assert!(inner.release_evidence.state.try_lock().is_ok());
            assert!(inner.handoff.try_lock().is_ok());
            let handle = NativeDeviceHandle { inner };
            let waker = std::task::Waker::noop();
            let mut cx = std::task::Context::from_waker(waker);
            assert!(matches!(
                std::pin::pin!(handle.close(false)).as_mut().poll(&mut cx),
                std::task::Poll::Ready(Ok(()))
            ));
            self.count.fetch_add(1, Ordering::SeqCst);
        }
    }
    #[test]
    fn joined_close_wakes_outside_lifecycle_and_evidence_locks() {
        let runtime = tokio::runtime::Builder::new_current_thread()
            .build()
            .unwrap();
        let handle = handle(Box::new(Backend(Arc::new(AtomicUsize::new(0)))));
        let wake = Arc::new(CloseWake {
            inner: Arc::downgrade(&handle.inner),
            count: AtomicUsize::new(0),
        });
        let waker = std::task::Waker::from(wake.clone());
        let mut cx = std::task::Context::from_waker(&waker);
        let mut close = std::pin::pin!(handle.close(false));
        {
            let _entered = runtime.enter();
            assert!(close.as_mut().poll(&mut cx).is_pending());
        }
        runtime.block_on(async {
            tokio::task::yield_now().await;
        });
        assert_eq!(wake.count.load(Ordering::SeqCst), 1);
        assert!(matches!(
            close.as_mut().poll(&mut cx),
            std::task::Poll::Ready(Ok(()))
        ));
    }
    struct TeardownWake {
        runtime: Mutex<Option<tokio::runtime::Runtime>>,
        inner: std::sync::Weak<NativeInner>,
    }
    impl std::task::Wake for TeardownWake {
        fn wake(self: Arc<Self>) {
            self.wake_by_ref();
        }
        fn wake_by_ref(self: &Arc<Self>) {
            assert!(self.inner.upgrade().unwrap().handoff.try_lock().is_ok());
            drop(self.runtime.lock().unwrap().take());
        }
    }
    #[test]
    fn canceled_granted_waiter_retries_interrupted_cleanup_after_unlock_waker_teardown() {
        let runtime = tokio::runtime::Builder::new_current_thread()
            .build()
            .unwrap();
        let closes = Arc::new(AtomicUsize::new(0));
        let handle = handle(Box::new(Backend(closes.clone())));
        // Private lease admission isolates mutex ownership from capability setup.
        let noop = std::task::Waker::noop();
        let mut cx = std::task::Context::from_waker(noop);
        let mut first = std::pin::pin!(handle.inner.lease());
        let first = match first.as_mut().poll(&mut cx) {
            std::task::Poll::Ready(lease) => lease,
            _ => panic!("first lease"),
        };
        let mut close = std::pin::pin!(handle.close(false));
        {
            let _entered = runtime.enter();
            assert!(close.as_mut().poll(&mut cx).is_pending());
        }
        let wake = Arc::new(TeardownWake {
            runtime: Mutex::new(Some(runtime)),
            inner: Arc::downgrade(&handle.inner),
        });
        let waker = std::task::Waker::from(wake);
        let mut queued = Box::pin(handle.inner.lease());
        assert!(queued
            .as_mut()
            .poll(&mut std::task::Context::from_waker(&waker))
            .is_pending());
        drop(first); // grants dormant waiter, which tears down close owner runtime
        assert_eq!(closes.load(Ordering::SeqCst), 0);
        assert_eq!(handle.pending_operations(), 1);
        assert!(!handle.resource_release_snapshot().resource_terminal);
        drop(queued); // release granted future BEFORE retrying interrupted close
        assert_eq!(handle.pending_operations(), 0);
        assert_eq!(closes.load(Ordering::SeqCst), 1);
        assert!(handle.resource_release_snapshot().resource_terminal);
        assert_eq!(handle.inner.control.lifecycle.load(Ordering::Acquire), 2);
    }
    struct PrefixReentry {
        owner: Arc<Mutex<Option<std::sync::Weak<NativeInner>>>>,
    }
    impl PrefixReentry {
        fn check(&self) {
            let inner = self
                .owner
                .lock()
                .unwrap()
                .as_ref()
                .unwrap()
                .upgrade()
                .unwrap();
            immediately_refused(NativeDeviceHandle { inner }.close(false));
        }
    }
    impl AsyncDeviceBackend for PrefixReentry {
        fn operations(&self) -> BTreeSet<Operation> {
            [Operation::Reset].into_iter().collect()
        }
        fn provides_dispatch_progress(&self) -> bool {
            self.check();
            false
        }
        fn recover(&mut self) -> DriverFuture<'_, ()> {
            self.check();
            Box::pin(async { Ok(()) })
        }
        fn close(&mut self) -> Result<()> {
            Ok(())
        }
    }
    #[test]
    fn synchronous_provider_prefixes_and_future_construction_are_guarded() {
        let owner = Arc::new(Mutex::new(None));
        let handle = handle(Box::new(PrefixReentry {
            owner: owner.clone(),
        }));
        *owner.lock().unwrap() = Some(Arc::downgrade(&handle.inner));
        let runtime = tokio::runtime::Builder::new_current_thread()
            .build()
            .unwrap();
        runtime.block_on(async {
            handle
                .run(Operation::Reset, |_| {
                    immediately_refused(handle.close(false));
                    Box::pin(async { Ok(()) })
                })
                .await
                .unwrap();
            handle.inner.control.recovery.store(true, Ordering::Release);
            handle.recover().await.unwrap();
            handle.close(false).await.unwrap();
        });
    }
    struct PanicWake;
    impl std::task::Wake for PanicWake {
        fn wake(self: Arc<Self>) {
            panic!("foreign waiter wake panic");
        }
        fn wake_by_ref(self: &Arc<Self>) {
            panic!("foreign waiter wake panic");
        }
    }
    #[test]
    fn panicking_unlock_waker_cannot_strand_lease_or_terminal_release() {
        let closes = Arc::new(AtomicUsize::new(0));
        let handle = handle(Box::new(Backend(closes.clone())));
        let runtime = tokio::runtime::Builder::new_current_thread()
            .build()
            .unwrap();
        let first = runtime.block_on(handle.inner.lease());
        let waker = std::task::Waker::from(Arc::new(PanicWake));
        let mut queued = Box::pin(handle.inner.lease());
        assert!(queued
            .as_mut()
            .poll(&mut std::task::Context::from_waker(&waker))
            .is_pending());
        drop(first); // foreign waker panic is contained, bookkeeping still ends
        assert_eq!(
            handle.inner.release_evidence.state.lock().unwrap().leases,
            0
        );
        handle.inner.interrupt_close();
        assert!(!handle.resource_release_snapshot().resource_terminal);
        drop(queued);
        assert!(handle.resource_release_snapshot().resource_terminal);
        assert_eq!(closes.load(Ordering::SeqCst), 1);
        assert_eq!(handle.pending_operations(), 0);
    }
    #[test]
    fn empty_refused_lease_cannot_hide_latched_resource_terminal() {
        let handle = handle(Box::new(Backend(Arc::new(AtomicUsize::new(0)))));
        let runtime = tokio::runtime::Builder::new_current_thread()
            .build()
            .unwrap();
        runtime.block_on(handle.close(false)).unwrap();
        assert!(handle.resource_release_snapshot().resource_terminal);
        let empty = runtime.block_on(handle.inner.lease());
        assert!(empty.is_none());
        assert!(handle.resource_release_snapshot().resource_terminal);
        assert!(handle
            .resource_release_snapshot()
            .release_result
            .unwrap()
            .is_ok());
        drop(empty);
        assert!(handle.resource_release_snapshot().resource_terminal);
    }
    #[test]
    fn panicking_close_waker_cannot_unpublish_terminal_record() {
        let handle = handle(Box::new(Backend(Arc::new(AtomicUsize::new(0)))));
        let runtime = tokio::runtime::Builder::new_current_thread()
            .build()
            .unwrap();
        let waker = std::task::Waker::from(Arc::new(PanicWake));
        let mut cx = std::task::Context::from_waker(&waker);
        let mut close = std::pin::pin!(handle.close(false));
        {
            let _entered = runtime.enter();
            assert!(close.as_mut().poll(&mut cx).is_pending());
        }
        runtime.block_on(async {
            tokio::task::yield_now().await;
        });
        assert!(handle.resource_release_snapshot().resource_terminal);
        assert!(matches!(
            close.as_mut().poll(&mut cx),
            std::task::Poll::Ready(Ok(()))
        ));
    }
    struct CountWake(AtomicUsize);
    impl std::task::Wake for CountWake {
        fn wake(self: Arc<Self>) {
            self.0.fetch_add(1, Ordering::SeqCst);
        }
        fn wake_by_ref(self: &Arc<Self>) {
            self.0.fetch_add(1, Ordering::SeqCst);
        }
    }
    #[test]
    fn one_panicking_join_waker_cannot_abandon_other_joiners() {
        let control = Control::new();
        assert!(control.begin_close(false));
        let panic = std::task::Waker::from(Arc::new(PanicWake));
        let healthy = Arc::new(CountWake(AtomicUsize::new(0)));
        let waker = std::task::Waker::from(healthy.clone());
        let mut bad = std::pin::pin!(control.wait_close(false));
        let mut good = std::pin::pin!(control.wait_close(false));
        assert!(bad
            .as_mut()
            .poll(&mut std::task::Context::from_waker(&panic))
            .is_pending());
        assert!(good
            .as_mut()
            .poll(&mut std::task::Context::from_waker(&waker))
            .is_pending());
        control.finish_close(Ok(()));
        assert_eq!(healthy.0.load(Ordering::SeqCst), 1);
        assert!(matches!(
            good.as_mut()
                .poll(&mut std::task::Context::from_waker(&waker)),
            std::task::Poll::Ready(Ok(()))
        ));
    }
}
