use crate::{
    budget::Budget,
    state::{err, identity},
    *,
};
use instrument_api::{cancellation::CancellationFlag, catalog::*, ErrorKind};
use std::{
    future::Future,
    sync::Arc,
    task::{Context, Poll, Waker},
    time::Duration,
};
trait Session: Sync {
    fn invoke(
        &self,
        request: CatalogRequest,
    ) -> WorkflowFuture<'_, (CatalogReply, DispatchReceipt)>;
    fn delay(&self, duration: Duration) -> WorkflowFuture<'_, ()>;
    fn cleanup(
        &self,
        request: CatalogRequest,
        budget: Arc<Budget>,
        stop: CancellationFlag,
    ) -> WorkflowFuture<'_, (CatalogReply, DispatchReceipt)>;
    fn budget(&self) -> &Arc<Budget>;
    fn check_publication(&self) -> WorkflowResult<()>;
    fn caller_cancelled(&self) -> bool;
    fn binding(&self) -> &BindingContext;
    fn snapshot(&self) -> ClientSnapshot;
    fn journal(&self) -> Vec<DispatchReceipt>;
    fn complete(&self) -> WorkflowResult<ClientSnapshot>;
    fn dispose(&self) -> ClientSnapshot;
    fn quarantine(&self);
}
impl Session for DeviceReservation<'_> {
    fn invoke(
        &self,
        request: CatalogRequest,
    ) -> WorkflowFuture<'_, (CatalogReply, DispatchReceipt)> {
        Box::pin(async move { self.invoke_receipt(request) })
    }
    fn delay(&self, duration: Duration) -> WorkflowFuture<'_, ()> {
        Box::pin(async move { self.delay(duration) })
    }
    fn cleanup(
        &self,
        request: CatalogRequest,
        budget: Arc<Budget>,
        stop: CancellationFlag,
    ) -> WorkflowFuture<'_, (CatalogReply, DispatchReceipt)> {
        Box::pin(async move {
            let mut outcome = self.cleanup(request, &budget, &stop)?;
            let value = outcome.accepted(Some(&budget), &stop)?;
            Ok((value, outcome.receipt.clone()))
        })
    }
    fn budget(&self) -> &Arc<Budget> {
        &self.budget
    }
    fn check_publication(&self) -> WorkflowResult<()> {
        self.check_publication()
    }
    fn caller_cancelled(&self) -> bool {
        self.caller_cancelled()
    }
    fn binding(&self) -> &BindingContext {
        self.binding()
    }
    fn snapshot(&self) -> ClientSnapshot {
        self.snapshot()
    }
    fn journal(&self) -> Vec<DispatchReceipt> {
        self.dispatches()
    }
    fn complete(&self) -> WorkflowResult<ClientSnapshot> {
        self.complete()
    }
    fn dispose(&self) -> ClientSnapshot {
        self.dispose_snapshot()
    }
    fn quarantine(&self) {
        self.quarantine()
    }
}
#[cfg(feature = "async")]
impl Session for AsyncDeviceReservation<'_> {
    fn invoke(
        &self,
        request: CatalogRequest,
    ) -> WorkflowFuture<'_, (CatalogReply, DispatchReceipt)> {
        Box::pin(async move { self.invoke_receipt(request).await })
    }
    fn delay(&self, duration: Duration) -> WorkflowFuture<'_, ()> {
        Box::pin(async move { self.delay(duration).await })
    }
    fn cleanup(
        &self,
        request: CatalogRequest,
        budget: Arc<Budget>,
        stop: CancellationFlag,
    ) -> WorkflowFuture<'_, (CatalogReply, DispatchReceipt)> {
        Box::pin(async move {
            let mut outcome = self.cleanup(request, &budget, &stop).await?;
            let value = outcome.accepted(Some(&budget), &stop)?;
            Ok((value, outcome.receipt.clone()))
        })
    }
    fn budget(&self) -> &Arc<Budget> {
        &self.budget
    }
    fn check_publication(&self) -> WorkflowResult<()> {
        self.budget.check_after_dispatch(&self.stop)
    }
    fn caller_cancelled(&self) -> bool {
        self.stop.is_cancelled()
    }
    fn binding(&self) -> &BindingContext {
        self.binding()
    }
    fn snapshot(&self) -> ClientSnapshot {
        self.snapshot()
    }
    fn journal(&self) -> Vec<DispatchReceipt> {
        self.dispatches()
    }
    fn complete(&self) -> WorkflowResult<ClientSnapshot> {
        self.complete()
    }
    fn dispose(&self) -> ClientSnapshot {
        self.dispose_snapshot()
    }
    fn quarantine(&self) {
        self.quarantine()
    }
}
// This driver is PRIVATE and is called only with a Sync reservation. Its futures
// contain immediate synchronous calls; it neither waits on nor bridges Native I/O.
pub(crate) fn run_sync<T>(future: impl Future<Output = WorkflowResult<T>>) -> WorkflowResult<T> {
    let mut future = std::pin::pin!(future);
    let waker = Waker::noop();
    match future.as_mut().poll(&mut Context::from_waker(waker)) {
        Poll::Ready(result) => result,
        Poll::Pending => Err(err(
            WorkflowErrorCode::Incomplete,
            "internal Sync recipe unexpectedly yielded",
        )),
    }
}
fn termination(failure: &WorkflowError, caller_cancelled: bool) -> WorkflowTermination {
    if failure.code == WorkflowErrorCode::Deadline {
        WorkflowTermination::Deadline
    } else if failure.caller_stop_at_failure.unwrap_or(caller_cancelled)
        && failure.driver.as_ref().is_some_and(|e| {
            matches!(
                e.kind,
                ErrorKind::Cancelled | ErrorKind::CancelledBeforeDispatch
            )
        })
    {
        WorkflowTermination::Cancelled
    } else {
        WorkflowTermination::Failed
    }
}
fn finish<S: Session, T>(
    session: &S,
    id: u64,
    data: Option<T>,
    mut failure: Option<WorkflowError>,
    cleanup: Vec<CleanupOutcome>,
    allow_partial: bool,
    rejected_data: Option<T>,
) -> WorkflowReport<T> {
    if let Some(error) = &mut failure {
        if error.caller_stop_at_failure.is_none() {
            error.caller_stop_at_failure = Some(session.caller_cancelled());
        }
    }
    if failure.is_none() {
        if let Err(error) = session.check_publication() {
            failure = Some(error);
        }
    }
    let dispatches = session.journal();
    let final_state = if failure.is_none() {
        match session.complete() {
            Ok(state) => state,
            Err(error) => {
                failure = Some(error);
                session.dispose()
            }
        }
    } else {
        session.dispose()
    };
    let termination = failure
        .as_ref()
        .map_or(WorkflowTermination::Complete, |failure| {
            termination(failure, session.caller_cancelled())
        });
    let (completed_value, partial_prefix) = if termination == WorkflowTermination::Complete {
        (data, None)
    } else if allow_partial {
        (None, data)
    } else {
        (None, None)
    };
    WorkflowReport {
        recipe_id: id,
        termination,
        completed_value,
        partial_prefix,
        rejected_data,
        primary_failure: failure,
        cleanup,
        final_state,
        dispatches,
    }
}
async fn sample<S: Session>(
    session: &S,
    request: CatalogRequest,
    unit: Unit,
) -> WorkflowResult<Observation> {
    let start = session.budget().elapsed()?;
    let (reply, dispatch) = session.invoke(request).await?;
    let value = reply.into_quantity()?;
    if value.unit != unit {
        return Err(err(
            WorkflowErrorCode::MetadataMismatch,
            "quantity unit does not match explicit recipe unit",
        ));
    }
    let end = session.budget().elapsed()?;
    session.check_publication()?;
    Ok(Observation {
        value,
        host_start: start,
        host_end: end,
        dispatch,
    })
}
async fn scalar<S: Session>(
    session: &S,
    plan: &ScalarSeriesPlan,
) -> WorkflowResult<WorkflowReport<ObservationSeries>> {
    let id = identity()?;
    let mut observations = Vec::with_capacity(plan.count.min(1024));
    let result = async {
        for index in 0..plan.count {
            observations.push(sample(session, plan.request.clone(), plan.unit).await?);
            if index + 1 < plan.count {
                session.delay(plan.delay).await?;
            }
        }
        Ok::<_, WorkflowError>(())
    }
    .await;
    Ok(finish(
        session,
        id,
        Some(ObservationSeries {
            unit: plan.unit,
            observations,
        }),
        result.err(),
        vec![],
        true,
        None,
    ))
}
async fn polling<S: Session>(
    session: &S,
    plan: &DcPollingPlan,
) -> WorkflowResult<WorkflowReport<ObservationSeries>> {
    let id = identity()?;
    let mut observations = Vec::with_capacity(plan.count.min(1024));
    let mut cleanup = Vec::new();
    let result = async {
        session
            .invoke(CatalogRequest::DmmBeginVoltageDcPolling {
                exclusive_control: true,
                zero_trigger_delay: true,
            })
            .await?;
        for index in 0..plan.count {
            observations.push(sample(session, CatalogRequest::DmmPollVoltageDc, Unit::Volt).await?);
            if index + 1 < plan.count {
                session.delay(plan.delay).await?;
            }
        }
        Ok::<_, WorkflowError>(())
    }
    .await;
    let mut failure = result.err();
    if let Some(error) = &mut failure {
        if error.caller_stop_at_failure.is_none() {
            error.caller_stop_at_failure = Some(session.caller_cancelled());
        }
    }
    let state = session.snapshot();
    if state.backend == BackendOwnership::PollingActive
        && state.health == ClientHealth::Reserved
        && !state.call_active
    {
        let budget = Budget::new(plan.options.clone(), true);
        let stop = CancellationFlag::default();
        let result = match budget {
            Ok(budget) => {
                session
                    .cleanup(CatalogRequest::DmmEndVoltageDcPolling, budget, stop)
                    .await
            }
            Err(failure) => Err(failure),
        };
        let dispatch = match &result {
            Ok((_, dispatch)) => Some(dispatch.clone()),
            Err(_) => session
                .snapshot()
                .last_dispatch
                .filter(|r| r.operation == CatalogOperation::DmmEndVoltageDcPolling),
        };
        if let Err(error) = &result {
            session.quarantine();
            if failure.is_none() {
                failure = Some(error.clone());
            }
        }
        cleanup.push(CleanupOutcome {
            step: "EndVoltageDcPolling".into(),
            attempted: dispatch.is_some(),
            disposition: if result.is_ok() {
                CleanupDisposition::Succeeded
            } else {
                CleanupDisposition::Unknown
            },
            failure: result.err(),
            dispatch,
            target_binding: session.binding().clone(),
        });
    } else {
        if failure.is_none() {
            failure = Some(err(
                WorkflowErrorCode::Incomplete,
                "polling End could not be admitted in a known healthy lifecycle",
            ));
        }
        cleanup.push(CleanupOutcome {
            step: "EndVoltageDcPolling".into(),
            attempted: false,
            disposition: CleanupDisposition::SkippedUnsafe,
            failure: Some(err(
                WorkflowErrorCode::Incomplete,
                "no End or replay on uncertain/closing state",
            )),
            dispatch: None,
            target_binding: session.binding().clone(),
        });
    }
    Ok(finish(
        session,
        id,
        Some(ObservationSeries {
            unit: Unit::Volt,
            observations,
        }),
        failure,
        cleanup,
        true,
        None,
    ))
}
async fn fetch_channels<S: Session>(
    session: &S,
    plan: &ScopeCapturePlan,
    channels: &mut Vec<ChannelCapture>,
) -> WorkflowResult<()> {
    let mut count = 0usize;
    for &channel in &plan.channels {
        let waveform = session
            .invoke(CatalogRequest::OscilloscopeCaptureWaveform { channel })
            .await?
            .0
            .into_calibrated_waveform()?;
        count = count.saturating_add(waveform.volts.len());
        if count > plan.max_values
            || plan
                .required_representation
                .or(plan.host_representation)
                .is_some_and(|r| r != waveform.representation)
        {
            return Err(err(
                WorkflowErrorCode::MetadataMismatch,
                "capture exceeds voltage bound or required representation",
            ));
        }
        channels.push(ChannelCapture { channel, waveform });
    }
    Ok(())
}

async fn scope<S: Session>(
    session: &S,
    plan: &ScopeCapturePlan,
) -> WorkflowResult<WorkflowReport<ScopeCaptureGroup>> {
    let id = identity()?;
    let mut channels = Vec::with_capacity(plan.channels.len());
    let result = async {
        session.invoke(CatalogRequest::OscilloscopeSingle).await?;
        session
            .invoke(CatalogRequest::OscilloscopeWaitSingle)
            .await?;
        fetch_channels(session, plan, &mut channels).await
    }
    .await;
    Ok(finish(
        session,
        id,
        Some(ScopeCaptureGroup {
            channels,
            relationship: CaptureRelationship::ExclusiveRecipeOnly,
            backend_epoch: AcquisitionEpochEvidence::Unknown,
        }),
        result.err(),
        vec![],
        true,
        None,
    ))
}
async fn wait_scope<S: Session>(
    session: &S,
    start: Duration,
    delay: Duration,
) -> WorkflowResult<()> {
    session.delay(delay).await?;
    if session.budget().elapsed()? < start + delay {
        return Err(err(
            WorkflowErrorCode::InvalidPlan,
            "scope delay ended before the next poll was allowed",
        ));
    }
    Ok(())
}

async fn bounded_scope<S: Session>(
    session: &S,
    plan: &BoundedScopeCapturePlan,
) -> WorkflowResult<WorkflowReport<ScopeAcquisition>> {
    let id = identity()?;
    let result = async {
        session.invoke(CatalogRequest::OscilloscopeSingle).await?;
        let deadline = session.budget().begin_scope_window(plan.poll_window)?;
        let mut pending = false;
        loop {
            let ready = match session.invoke(CatalogRequest::OscilloscopePollSingle).await {
                Ok((reply, _)) => reply.into_boolean()?,
                // This private reservation has no concurrent invoker. Its previous
                // accepted poll was validated, so it cannot supply this refusal.
                Err(failure)
                    if pending
                        && failure.code == WorkflowErrorCode::Deadline
                        && failure.observation_failure.is_none()
                        && session.snapshot().last_dispatch.is_some_and(|d| {
                            d.operation == CatalogOperation::OscilloscopePollSingle
                                && d.disposition == DispatchDisposition::NeverDispatched
                                && d.deadline_before_dispatch
                                && d.backend_started == Some(false)
                                && !d.value_validated
                                && d.provider_terminal
                                && d.runtime_recovery_required != Some(true)
                        }) =>
                {
                    break
                }
                Err(failure) => return Err(failure),
            };
            let elapsed = session.budget().sampled_elapsed();
            if ready {
                let mut channels = Vec::with_capacity(plan.capture.channels.len());
                fetch_channels(session, &plan.capture, &mut channels).await?;
                return Ok(ScopeAcquisition::Captured(ScopeCaptureGroup {
                    channels,
                    relationship: CaptureRelationship::ExclusiveRecipeOnly,
                    backend_epoch: AcquisitionEpochEvidence::Unknown,
                }));
            }

            pending = true;
            session
                .budget()
                .require_poll_interval(deadline, plan.poll_interval);
            let delay = (deadline - elapsed).min(plan.poll_interval);
            if !delay.is_zero() {
                wait_scope(session, elapsed, delay).await?;
            }
            if deadline.saturating_sub(session.budget().sampled_elapsed()) < plan.poll_interval {
                break;
            }
        }
        // Only a validated pending status and no subsequent provider dispatch
        // reach this point. Wait out any short tail without a bus lease.
        session.check_publication()?;
        let now = session.budget().sampled_elapsed();
        if now < deadline {
            wait_scope(session, now, deadline - now).await?;
        }
        session
            .invoke(CatalogRequest::OscilloscopeAbortAcquisition)
            .await?
            .0
            .into_unit()?;
        Ok(ScopeAcquisition::PendingAborted)
    }
    .await;
    let (value, failure) = match result {
        Ok(value) => (Some(value), None),
        Err(failure) => (None, Some(failure)),
    };
    Ok(finish(session, id, value, failure, vec![], false, None))
}

async fn zero_span<S: Session>(
    session: &S,
    plan: &ZeroSpanPlan,
) -> WorkflowResult<WorkflowReport<ZeroSpanCapture>> {
    let id = identity()?;
    let mut data = None;
    let mut rejected = None;
    let result = async {
        for request in &plan.setup {
            session.invoke(request.clone()).await?;
        }
        let mut ready = false;
        for index in 0..plan.max_queries {
            if session
                .invoke(CatalogRequest::SpectrumAnalyzerReadSweepComplete {
                    timeout_seconds: None,
                })
                .await?
                .0
                .into_boolean()?
            {
                ready = true;
                break;
            }
            if index + 1 < plan.max_queries {
                session.delay(plan.poll_interval).await?;
            }
        }
        if !ready {
            return Err(err(
                WorkflowErrorCode::Deadline,
                "readiness count budget exhausted; sweep remains fenced",
            ));
        }
        let trace = session
            .invoke(CatalogRequest::SpectrumAnalyzerFetchCompletedTimeTrace)
            .await?
            .0
            .into_spectrum_time_trace()?;
        let matches = trace.carrier_hz == plan.carrier_hz
            && trace.amplitude_unit == plan.unit
            && trace.input_impedance_ohms == Some(plan.input_ohms)
            && trace.dbm_calibration_impedance_ohms == plan.calibration
            && trace.reference_level == plan.reference_level
            && (trace.reported_sweep_time_seconds - plan.sweep_seconds).abs() <= plan.tolerance;
        let capture = ZeroSpanCapture {
            requested: plan.clone(),
            backend_reported: trace,
            input_impedance_provenance: MetadataProvenance::BackendReported,
        };
        if !matches {
            session.quarantine();
            rejected = Some(capture);
            return Err(err(
                WorkflowErrorCode::MetadataMismatch,
                "backend-reported sweep metadata differs from requested settings",
            ));
        }
        session.check_publication()?;
        data = Some(capture);
        Ok::<_, WorkflowError>(())
    }
    .await;
    Ok(finish(
        session,
        id,
        data,
        result.err(),
        vec![],
        false,
        rejected,
    ))
}
impl SyncDeviceClient {
    pub fn sample_series(
        &self,
        plan: &ScalarSeriesPlan,
        stop: CancellationFlag,
    ) -> WorkflowResult<WorkflowReport<ObservationSeries>> {
        let session = self.reserve([plan.request.operation()], plan.options.clone(), stop)?;
        run_sync(scalar(&session, plan))
    }
    pub fn poll_voltage_dc(
        &self,
        plan: &DcPollingPlan,
        stop: CancellationFlag,
    ) -> WorkflowResult<WorkflowReport<ObservationSeries>> {
        let session = self.reserve(
            [
                CatalogOperation::DmmBeginVoltageDcPolling,
                CatalogOperation::DmmPollVoltageDc,
                CatalogOperation::DmmEndVoltageDcPolling,
            ],
            plan.options.clone(),
            stop,
        )?;
        run_sync(polling(&session, plan))
    }
    pub fn capture_channels(
        &self,
        plan: &ScopeCapturePlan,
        stop: CancellationFlag,
    ) -> WorkflowResult<WorkflowReport<ScopeCaptureGroup>> {
        let session = self.reserve(
            [
                CatalogOperation::OscilloscopeSingle,
                CatalogOperation::OscilloscopeWaitSingle,
                CatalogOperation::OscilloscopeCaptureWaveform,
            ],
            plan.options.clone(),
            stop,
        )?;
        run_sync(scope(&session, plan))
    }
    /// Preflight both polling and verified abort before arming. Never retries a failed operation.
    pub fn capture_channels_bounded(
        &self,
        plan: &BoundedScopeCapturePlan,
        stop: CancellationFlag,
    ) -> WorkflowResult<WorkflowReport<ScopeAcquisition>> {
        let session = self.reserve(
            BoundedScopeCapturePlan::REQUIRED_OPERATIONS,
            plan.capture.options.clone(),
            stop,
        )?;
        run_sync(bounded_scope(&session, plan))
    }
    pub fn capture_zero_span(
        &self,
        plan: &ZeroSpanPlan,
        stop: CancellationFlag,
    ) -> WorkflowResult<WorkflowReport<ZeroSpanCapture>> {
        let mut required: Vec<_> = plan.setup.iter().map(CatalogRequest::operation).collect();
        required.extend([
            CatalogOperation::SpectrumAnalyzerReadSweepComplete,
            CatalogOperation::SpectrumAnalyzerFetchCompletedTimeTrace,
        ]);
        let session = self.reserve(required, plan.options.clone(), stop)?;
        run_sync(zero_span(&session, plan))
    }
}
#[cfg(feature = "async")]
impl AsyncDeviceClient {
    pub async fn sample_series(
        &self,
        plan: &ScalarSeriesPlan,
        stop: CancellationFlag,
    ) -> WorkflowResult<WorkflowReport<ObservationSeries>> {
        let session = self.reserve([plan.request.operation()], plan.options.clone(), stop)?;
        scalar(&session, plan).await
    }
    pub async fn poll_voltage_dc(
        &self,
        plan: &DcPollingPlan,
        stop: CancellationFlag,
    ) -> WorkflowResult<WorkflowReport<ObservationSeries>> {
        let session = self.reserve(
            [
                CatalogOperation::DmmBeginVoltageDcPolling,
                CatalogOperation::DmmPollVoltageDc,
                CatalogOperation::DmmEndVoltageDcPolling,
            ],
            plan.options.clone(),
            stop,
        )?;
        polling(&session, plan).await
    }
    pub async fn capture_channels(
        &self,
        plan: &ScopeCapturePlan,
        stop: CancellationFlag,
    ) -> WorkflowResult<WorkflowReport<ScopeCaptureGroup>> {
        let session = self.reserve(
            [
                CatalogOperation::OscilloscopeSingle,
                CatalogOperation::OscilloscopeWaitSingle,
                CatalogOperation::OscilloscopeCaptureWaveform,
            ],
            plan.options.clone(),
            stop,
        )?;
        scope(&session, plan).await
    }
    /// Preflight both polling and verified abort before arming. Never retries a failed operation.
    pub async fn capture_channels_bounded(
        &self,
        plan: &BoundedScopeCapturePlan,
        stop: CancellationFlag,
    ) -> WorkflowResult<WorkflowReport<ScopeAcquisition>> {
        let session = self.reserve(
            BoundedScopeCapturePlan::REQUIRED_OPERATIONS,
            plan.capture.options.clone(),
            stop,
        )?;
        bounded_scope(&session, plan).await
    }
    pub async fn capture_zero_span(
        &self,
        plan: &ZeroSpanPlan,
        stop: CancellationFlag,
    ) -> WorkflowResult<WorkflowReport<ZeroSpanCapture>> {
        let mut required: Vec<_> = plan.setup.iter().map(CatalogRequest::operation).collect();
        required.extend([
            CatalogOperation::SpectrumAnalyzerReadSweepComplete,
            CatalogOperation::SpectrumAnalyzerFetchCompletedTimeTrace,
        ]);
        let session = self.reserve(required, plan.options.clone(), stop)?;
        zero_span(&session, plan).await
    }
}
