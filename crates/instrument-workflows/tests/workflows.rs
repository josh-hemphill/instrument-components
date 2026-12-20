use instrument_api::{cancellation::CancellationFlag, catalog::*, *};
use instrument_runtime::*;
use instrument_workflows::*;
use std::{
    collections::BTreeSet,
    sync::{
        atomic::{AtomicBool, AtomicUsize, Ordering},
        Arc, Mutex,
    },
    time::Duration,
};
type Hook = Arc<dyn Fn(&CatalogRequest) + Send + Sync>;
#[derive(Default)]
struct Trace {
    calls: Mutex<Vec<CatalogRequest>>,
    hook: Mutex<Option<Hook>>,
    closes: AtomicUsize,
    opens: AtomicUsize,
    fail: AtomicBool,
    error_kind: Mutex<Option<ErrorKind>>,
    on_catalog: Mutex<Option<Arc<dyn Fn() + Send + Sync>>>,
    on_open: Mutex<Option<Arc<dyn Fn() + Send + Sync>>>,
    not_ready: AtomicUsize,
    invalid_status: AtomicBool,
    omitted_operation: Mutex<Option<Operation>>,
    settings: Mutex<Settings>,
    #[cfg(feature = "async")]
    native_pending: AtomicBool,
    #[cfg(feature = "async")]
    native_active: AtomicUsize,
}
struct Settings {
    carrier: f64,
    input: f64,
    reference: f64,
    sweep: f64,
    unit: SpectrumAmplitudeUnit,
}
impl Default for Settings {
    fn default() -> Self {
        Self {
            carrier: 1000.0,
            input: 50.0,
            reference: -20.0,
            sweep: 1.0,
            unit: SpectrumAmplitudeUnit::Dbm,
        }
    }
}
fn ops() -> BTreeSet<Operation> {
    KNOWN_ROLES
        .iter()
        .map(|(o, _)| o.runtime_operation())
        .collect()
}
struct Backend(Arc<Trace>);
impl Backend {
    fn catalog_lookup(&self) {
        let hook = self.0.on_catalog.lock().unwrap().clone();
        if let Some(hook) = hook {
            hook();
        }
    }
    fn reply(&self, request: CatalogRequest) -> Result<CatalogReply> {
        self.0.calls.lock().unwrap().push(request.clone());
        let hook = self.0.hook.lock().unwrap().clone();
        if let Some(hook) = hook {
            hook(&request);
        }
        if let Some(kind) = *self.0.error_kind.lock().unwrap() {
            return Err(DriverError::new(kind, "synthetic provider refusal"));
        }
        if self.0.fail.load(Ordering::Acquire) {
            return Err(DriverError::new(ErrorKind::Transport, "synthetic failure"));
        }
        let mut s = self.0.settings.lock().unwrap();
        match request {
            CatalogRequest::SpectrumAnalyzerSetReferenceLevel {
                level,
                amplitude_unit,
            } => {
                s.reference = level;
                s.unit = amplitude_unit;
            }
            CatalogRequest::SpectrumAnalyzerSetInputImpedance { ohms } => s.input = ohms,
            CatalogRequest::SpectrumAnalyzerSetCenterFrequency { hz } => s.carrier = hz,
            CatalogRequest::SpectrumAnalyzerSetSweepTime { seconds } => s.sweep = seconds,
            CatalogRequest::OscilloscopeConfigurePulseWidthTrigger { .. } => {
                return Ok(CatalogReply::Quantity(Quantity {
                    value: 0.0120001,
                    unit: Unit::Second,
                    status: MeasurementStatus::Valid,
                }))
            }
            CatalogRequest::OscilloscopeCaptureWaveform { channel } => {
                return Ok(CatalogReply::CalibratedWaveform(CalibratedWaveform {
                    time_s: vec![0.0, 1.0],
                    volts: vec![channel as f64, channel as f64 + 1.0],
                    representation: WaveformRepresentation::Samples,
                    envelope_bin_duration_s: None,
                }))
            }
            CatalogRequest::OscilloscopeAbortAcquisition
                if self.0.invalid_status.load(Ordering::Acquire) =>
            {
                return Ok(CatalogReply::Boolean(true))
            }
            CatalogRequest::OscilloscopePollSingle
                if self.0.invalid_status.load(Ordering::Acquire)
                    && self.0.not_ready.load(Ordering::Acquire) == 0 =>
            {
                return Ok(CatalogReply::Unit)
            }
            CatalogRequest::OscilloscopePollSingle
            | CatalogRequest::SpectrumAnalyzerReadSweepComplete { .. } => {
                let mut n = self.0.not_ready.load(Ordering::Acquire);
                while n > 0 {
                    match self.0.not_ready.compare_exchange(
                        n,
                        n - 1,
                        Ordering::AcqRel,
                        Ordering::Acquire,
                    ) {
                        Ok(_) => break,
                        Err(actual) => n = actual,
                    }
                }
                return Ok(CatalogReply::Boolean(n == 0));
            }
            CatalogRequest::SpectrumAnalyzerFetchCompletedTimeTrace => {
                return Ok(CatalogReply::SpectrumTimeTrace(SpectrumTimeTrace {
                    nominal_time_s: vec![0.0, s.sweep],
                    amplitudes: vec![-20.0, -30.0],
                    amplitude_unit: s.unit,
                    reported_sweep_time_seconds: s.sweep,
                    carrier_hz: s.carrier,
                    time_basis: SpectrumTimeBasis::NominalSweepPositions,
                    resolution_bandwidth_hz: 100.0,
                    video_bandwidth_hz: Some(100.0),
                    video_filter_enabled: Some(true),
                    reference_level: s.reference,
                    db_per_division: 10.0,
                    representation: SpectrumRepresentation::PeakBins,
                    bin_duration_s: s.sweep,
                    input_impedance_ohms: Some(s.input),
                    dbm_calibration_impedance_ohms: if s.unit == SpectrumAmplitudeUnit::Dbm {
                        Some(s.input)
                    } else {
                        None
                    },
                }))
            }
            _ => {}
        }
        let meta = request.operation().metadata();
        Ok(match meta.result {
            ReplyKind::Unit => CatalogReply::Unit,
            ReplyKind::Quantity => CatalogReply::Quantity(Quantity {
                value: 2.0,
                unit: if meta.unit == Unit::ConfiguredDmm {
                    Unit::Volt
                } else {
                    meta.unit
                },
                status: MeasurementStatus::Valid,
            }),
            ReplyKind::Boolean => CatalogReply::Boolean(false),
            ReplyKind::Count => CatalogReply::Count(0),
            _ => panic!("unimplemented fixture reply"),
        })
    }
}
impl CatalogBackend for Backend {
    fn invoke(&mut self, request: CatalogRequest) -> Result<CatalogReply> {
        self.reply(request)
    }
}
impl DeviceBackend for Backend {
    fn operations(&self) -> BTreeSet<Operation> {
        let mut available = ops();
        if let Some(missing) = *self.0.omitted_operation.lock().unwrap() {
            available.remove(&missing);
        }
        available
    }
    fn catalog(&mut self) -> Option<&mut dyn CatalogBackend> {
        self.catalog_lookup();
        Some(self)
    }
    fn close(&mut self) -> Result<()> {
        self.0.closes.fetch_add(1, Ordering::AcqRel);
        Ok(())
    }
}
#[cfg(feature = "async")]
impl LocalCatalogBackend for Backend {
    fn invoke(&mut self, request: CatalogRequest) -> Result<CatalogReply> {
        self.reply(request)
    }
}
#[cfg(feature = "async")]
impl WorkerBackend for Backend {
    fn operations(&self) -> BTreeSet<Operation> {
        ops()
    }
    fn catalog(&mut self) -> Option<&mut dyn LocalCatalogBackend> {
        self.catalog_lookup();
        Some(self)
    }
    fn close(&mut self) -> Result<()> {
        DeviceBackend::close(self)
    }
}
#[cfg(feature = "async")]
impl AsyncCatalogBackend for Backend {
    fn invoke_async(&mut self, request: CatalogRequest) -> DriverFuture<'_, CatalogReply> {
        struct Active(Arc<Trace>);
        impl Drop for Active {
            fn drop(&mut self) {
                self.0.native_active.fetch_sub(1, Ordering::AcqRel);
            }
        }
        Box::pin(async move {
            self.0.native_active.fetch_add(1, Ordering::AcqRel);
            let _active = Active(self.0.clone());
            let result = self.reply(request);
            if self.0.native_pending.load(Ordering::Acquire) {
                std::future::pending::<()>().await;
            }
            result
        })
    }
}
#[cfg(feature = "async")]
impl AsyncDeviceBackend for Backend {
    fn operations(&self) -> BTreeSet<Operation> {
        ops()
    }
    fn catalog(&mut self) -> Option<&mut dyn AsyncCatalogBackend> {
        self.catalog_lookup();
        Some(self)
    }
    fn close(&mut self) -> Result<()> {
        DeviceBackend::close(self)
    }
}
struct Factory(Arc<Trace>);
impl DriverFactory for Factory {
    fn descriptor(&self) -> DriverDescriptor {
        DriverDescriptor {
            id: "test.workflows".into(),
            contract_major: CONTRACT_MAJOR,
            rules: vec![MatchRule::ExactIdentity {
                scheme: "test".into(),
                manufacturer: "Example".into(),
                model: "Workflow".into(),
            }],
            operations: ops(),
        }
    }
    fn open(&self, _: &OpenContext<'_>) -> Result<Box<dyn DeviceBackend>> {
        self.0.opens.fetch_add(1, Ordering::AcqRel);
        let hook = self.0.on_open.lock().unwrap().clone();
        if let Some(hook) = hook {
            hook();
        }
        Ok(Box::new(Backend(self.0.clone())))
    }
    fn execution_modes(&self) -> BTreeSet<ExecutionMode> {
        [
            ExecutionMode::Sync,
            ExecutionMode::WorkerAsync,
            ExecutionMode::NativeAsync,
        ]
        .into()
    }
    #[cfg(feature = "async")]
    fn open_worker(&self, _: &OpenContext<'_>) -> Result<Box<dyn WorkerBackend>> {
        self.0.opens.fetch_add(1, Ordering::AcqRel);
        let hook = self.0.on_open.lock().unwrap().clone();
        if let Some(hook) = hook {
            hook();
        }
        Ok(Box::new(Backend(self.0.clone())))
    }
    #[cfg(feature = "async")]
    fn open_native<'a>(
        &'a self,
        _: &'a OpenContext<'_>,
    ) -> DriverFuture<'a, Box<dyn AsyncDeviceBackend>> {
        self.0.opens.fetch_add(1, Ordering::AcqRel);
        Box::pin(
            async move { Ok(Box::new(Backend(self.0.clone())) as Box<dyn AsyncDeviceBackend>) },
        )
    }
}
fn candidate() -> Candidate {
    Candidate {
        endpoint: Endpoint {
            scheme: "test".into(),
            address: "workflows".into(),
        },
        identity: Identity {
            manufacturer: Some("Example".into()),
            model: Some("Workflow".into()),
            ..Default::default()
        },
    }
}
fn registry(trace: &Arc<Trace>) -> DriverRegistry {
    DriverRegistry::new([Arc::new(Factory(trace.clone())) as Arc<dyn DriverFactory>]).unwrap()
}
fn open(trace: &Arc<Trace>) -> SyncDeviceClient {
    SyncDeviceClient::open(
        &registry(trace),
        &candidate(),
        &Selection::default(),
        [],
        ConnectionOwnership::Owned,
    )
    .unwrap()
}
fn options() -> WorkflowOptions {
    WorkflowOptions::new(Duration::from_secs(5)).unwrap()
}
fn stop() -> CancellationFlag {
    CancellationFlag::default()
}
fn calls(t: &Trace) -> Vec<CatalogOperation> {
    t.calls
        .lock()
        .unwrap()
        .iter()
        .map(CatalogRequest::operation)
        .collect()
}
fn scope() -> ScopeCapturePlan {
    ScopeCapturePlan::new(
        [1, 2],
        [1, 2],
        options(),
        100,
        Some(WaveformRepresentation::Samples),
        Some(WaveformRepresentation::Samples),
    )
    .unwrap()
}
fn zero() -> ZeroSpanPlan {
    ZeroSpanPlan::new(
        ZeroSpanSettings {
            carrier_hz: 1000.0,
            input_ohms: 50.0,
            unit: SpectrumAmplitudeUnit::Dbm,
            reference_level: -20.0,
            sweep_seconds: 1.0,
            poll_interval: Duration::from_millis(1),
            max_readiness_queries: 10,
            sweep_time_tolerance_seconds: 0.0,
            ungated_normal_mode_confirmed: true,
            declared_dbm_calibration_impedance_ohms: Some(50.0),
            require_actual_impedance_readback: false,
        },
        options(),
    )
    .unwrap()
}
#[test]
fn views_share_admission_and_acquired_drop_remains_fenced() {
    let t = Arc::new(Trace::default());
    let client = open(&t);
    let reservation = client
        .reserve([CatalogOperation::OscilloscopeSingle], options(), stop())
        .unwrap();
    assert_eq!(
        client.as_switch().open_all().unwrap_err().kind,
        ErrorKind::InvalidArgument
    );
    reservation.as_oscilloscope().single().unwrap();
    assert_eq!(
        reservation.complete().unwrap_err().code,
        WorkflowErrorCode::Incomplete
    );
    drop(reservation);
    assert_eq!(client.snapshot().health, ClientHealth::Quarantined);
    assert_eq!(client.snapshot().backend, BackendOwnership::ScopePending);
    assert!(client.retire_owned_state(false, &stop()).is_err());
    client.retire_owned_state(true, &stop()).unwrap();
    assert_eq!(client.snapshot().health, ClientHealth::Idle);
    client.close(false).unwrap();
    assert_eq!(t.closes.load(Ordering::Acquire), 1);
}
#[test]
fn owned_sync_scope_is_one_arm_wait_many_captures_then_reusable() {
    let t = Arc::new(Trace::default());
    let client = open(&t);
    let report = client.capture_channels(&scope(), stop()).unwrap();
    assert_eq!(report.require_complete().unwrap().channels.len(), 2);
    assert_eq!(report.final_state.backend, BackendOwnership::None);
    assert_eq!(
        report.require_complete().unwrap().backend_epoch,
        AcquisitionEpochEvidence::Unknown
    );
    assert_eq!(
        calls(&t),
        vec![
            CatalogOperation::OscilloscopeSingle,
            CatalogOperation::OscilloscopeWaitSingle,
            CatalogOperation::OscilloscopeCaptureWaveform,
            CatalogOperation::OscilloscopeCaptureWaveform
        ]
    );
    client.as_switch().open_all().unwrap();
    client.close(false).unwrap();
}
#[test]
fn polling_has_exact_begin_reads_end_and_series_brackets() {
    let t = Arc::new(Trace::default());
    let client = open(&t);
    let report = client
        .poll_voltage_dc(
            &DcPollingPlan::new(3, Duration::ZERO, true, true, options()).unwrap(),
            stop(),
        )
        .unwrap();
    assert_eq!(report.require_complete().unwrap().observations.len(), 3);
    assert_eq!(
        calls(&t),
        vec![
            CatalogOperation::DmmBeginVoltageDcPolling,
            CatalogOperation::DmmPollVoltageDc,
            CatalogOperation::DmmPollVoltageDc,
            CatalogOperation::DmmPollVoltageDc,
            CatalogOperation::DmmEndVoltageDcPolling
        ]
    );
    assert_eq!(report.cleanup[0].disposition, CleanupDisposition::Succeeded);
    assert!(report
        .require_complete()
        .unwrap()
        .observations
        .iter()
        .all(|o| o.host_end >= o.host_start));
    assert_eq!(report.dispatches.len(), 5);
    client.close(false).unwrap();
}
#[test]
fn zero_span_is_ref_unit_first_no_fresh_fetch_and_reports_backend_provenance() {
    let t = Arc::new(Trace::default());
    let client = open(&t);
    let report = client.capture_zero_span(&zero(), stop()).unwrap();
    assert_eq!(
        report
            .require_complete()
            .unwrap()
            .input_impedance_provenance,
        MetadataProvenance::BackendReported
    );
    let calls = calls(&t);
    assert_eq!(
        calls[0],
        CatalogOperation::SpectrumAnalyzerSetReferenceLevel
    );
    assert_eq!(
        calls
            .iter()
            .filter(|o| **o == CatalogOperation::SpectrumAnalyzerSingleSweep)
            .count(),
        1
    );
    assert_eq!(
        calls.last(),
        Some(&CatalogOperation::SpectrumAnalyzerFetchCompletedTimeTrace)
    );
    assert_eq!(report.final_state.backend, BackendOwnership::SweepConsumed);
    client.close(false).unwrap();
}
#[test]
fn rejected_split_operations_and_cancelled_clean_call_do_no_io() {
    let t = Arc::new(Trace::default());
    let client = open(&t);
    assert!(client
        .try_invoke(CatalogRequest::DmmInitiate, &stop())
        .is_err());
    let stopped = stop();
    stopped.cancel();
    assert!(client
        .try_invoke(CatalogRequest::SwitchOpenAll, &stopped)
        .is_err());
    assert!(calls(&t).is_empty());
    assert_eq!(client.snapshot().health, ClientHealth::Idle);
    client.close(false).unwrap();
}
#[test]
fn passive_preflight_does_not_open_and_opened_evidence_has_binding() {
    let t = Arc::new(Trace::default());
    let requirements = WorkflowRequirements::new(
        ExecutionMode::Sync,
        RequirementSet {
            operations: [CatalogOperation::SwitchOpenAll].into(),
            channels: [1].into(),
            ..Default::default()
        },
    )
    .unwrap();
    let report = requirements
        .inspect(&registry(&t), &candidate(), &Selection::default(), None)
        .unwrap();
    assert!(report.has_unknown());
    assert_eq!(t.opens.load(Ordering::Acquire), 0);
    let client = open(&t);
    let report = requirements
        .evaluate_opened(
            &client,
            Some(&EndpointFacts {
                channels: Some([1].into()),
                ..Default::default()
            }),
        )
        .unwrap();
    assert!(!report.has_unknown());
    assert!(!report.has_known_failure());
    assert_eq!(
        report.binding.unwrap().client_id,
        client.binding().client_id
    );
    client.close(false).unwrap();
}

#[test]
fn scalar_series_and_uncertain_sync_poll_keep_primary_error_without_end() {
    let t = Arc::new(Trace::default());
    let client = open(&t);
    let plan = ScalarSeriesPlan::new(
        CatalogRequest::DmmMeasureVoltageDc { range: None },
        Unit::Volt,
        2,
        Duration::ZERO,
        options(),
    )
    .unwrap();
    let report = client.sample_series(&plan, stop()).unwrap();
    assert_eq!(report.require_complete().unwrap().observations.len(), 2);
    t.calls.lock().unwrap().clear();
    let token = stop();
    let cancelled = token.clone();
    *t.hook.lock().unwrap() = Some(Arc::new(move |request| {
        if matches!(request, CatalogRequest::DmmBeginVoltageDcPolling { .. }) {
            cancelled.cancel();
        }
    }));
    let report = client
        .poll_voltage_dc(
            &DcPollingPlan::new(2, Duration::ZERO, true, true, options()).unwrap(),
            token,
        )
        .unwrap();
    assert_eq!(report.termination, WorkflowTermination::Cancelled);
    assert_eq!(report.final_state.backend, BackendOwnership::Unknown);
    assert_eq!(report.final_state.health, ClientHealth::Quarantined);
    assert!(!calls(&t).contains(&CatalogOperation::DmmEndVoltageDcPolling));
    client.close(false).unwrap();
}
#[test]
fn cleanup_failed_current_participant_does_not_suppress_healthy_independent_off() {
    let a = Arc::new(Trace::default());
    let b = Arc::new(Trace::default());
    let ca = open(&a);
    let cb = open(&b);
    let ra = ca
        .reserve(
            [CatalogOperation::DcPowerSupplyOutputEnable],
            options(),
            stop(),
        )
        .unwrap();
    let rb = cb
        .reserve(
            [CatalogOperation::DcPowerSupplyOutputEnable],
            options(),
            stop(),
        )
        .unwrap();
    a.fail.store(true, Ordering::Release);
    assert!(ra
        .try_invoke(CatalogRequest::DcPowerSupplyOutputEnable {
            channel: 1,
            enabled: false
        })
        .is_err());
    b.calls.lock().unwrap().clear();
    let plan = CleanupPlan::new([
        CleanupStep::new(
            "uncertain",
            ca.binding().client_id,
            CleanupAction::DisableDcOutput { channel: 1 },
            true,
            [],
        )
        .unwrap(),
        CleanupStep::new(
            "healthy",
            cb.binding().client_id,
            CleanupAction::DisableDcOutput { channel: 1 },
            true,
            [],
        )
        .unwrap(),
    ])
    .unwrap();
    let outcomes = run_cleanup(
        &plan,
        [CleanupParticipant::Sync(&ra), CleanupParticipant::Sync(&rb)],
        options(),
        stop(),
    )
    .unwrap();
    assert_eq!(outcomes[0].disposition, CleanupDisposition::Unknown);
    assert_eq!(outcomes[1].disposition, CleanupDisposition::Succeeded);
    assert_eq!(calls(&b), vec![CatalogOperation::DcPowerSupplyOutputEnable]);
    rb.complete().unwrap();
    ca.close(false).unwrap();
    cb.close(false).unwrap();
}
#[test]
fn stale_cleanup_owner_rejects_whole_plan_before_any_traffic() {
    let a = Arc::new(Trace::default());
    let b = Arc::new(Trace::default());
    let ca = open(&a);
    let cb = open(&b);
    let ra = ca
        .reserve(
            [CatalogOperation::DcPowerSupplyOutputEnable],
            options(),
            stop(),
        )
        .unwrap();
    ra.complete().unwrap();
    let replacement = ca
        .reserve(
            [CatalogOperation::DcPowerSupplyOutputEnable],
            options(),
            stop(),
        )
        .unwrap();
    let rb = cb
        .reserve(
            [CatalogOperation::DcPowerSupplyOutputEnable],
            options(),
            stop(),
        )
        .unwrap();
    let plan = CleanupPlan::new([
        CleanupStep::new(
            "healthy",
            cb.binding().client_id,
            CleanupAction::DisableDcOutput { channel: 1 },
            true,
            [],
        )
        .unwrap(),
        CleanupStep::new(
            "stale",
            ca.binding().client_id,
            CleanupAction::DisableDcOutput { channel: 1 },
            true,
            [],
        )
        .unwrap(),
    ])
    .unwrap();
    assert!(run_cleanup(
        &plan,
        [CleanupParticipant::Sync(&ra), CleanupParticipant::Sync(&rb)],
        options(),
        stop()
    )
    .is_err());
    assert!(calls(&a).is_empty() && calls(&b).is_empty());
    replacement.complete().unwrap();
    rb.complete().unwrap();
    ca.close(false).unwrap();
    cb.close(false).unwrap();
}
#[cfg(feature = "async")]
mod asynchronous {
    use super::*;
    use std::{
        future::Future,
        pin::Pin,
        task::{Context, Poll, Waker},
    };
    fn runtime(time: bool) -> tokio::runtime::Runtime {
        let mut b = tokio::runtime::Builder::new_multi_thread();
        b.worker_threads(2);
        if time {
            b.enable_time();
        }
        b.build().unwrap()
    }
    async fn open_async(t: &Arc<Trace>, worker: bool) -> AsyncDeviceClient {
        if worker {
            AsyncDeviceClient::open_worker(
                &registry(t),
                &candidate(),
                &Selection::default(),
                [],
                ConnectionOwnership::Owned,
            )
            .await
            .unwrap()
        } else {
            AsyncDeviceClient::open_native(
                &registry(t),
                &candidate(),
                &Selection::default(),
                [],
                ConnectionOwnership::Owned,
            )
            .await
            .unwrap()
        }
    }
    fn poll_once<T>(future: Pin<&mut impl Future<Output = T>>) -> Poll<T> {
        let waker = Waker::noop();
        future.poll(&mut Context::from_waker(waker))
    }
    #[test]
    fn bounded_scope_transcripts_async() {
        runtime(true).block_on(async {
            for worker in [false, true] {
                for row in scope_cases() {
                    let (t, plan, stop) = setup_scope_case(row);
                    let client = open_async(&t, worker).await;
                    let report = client.capture_channels_bounded(&plan, stop).await.unwrap();
                    assert_scope_case(row, &t, report);
                    client.close(false).await.unwrap();
                }
            }
        });
    }
    #[test]
    fn owned_scope_admission_after_catalog_lookup_async() {
        runtime(true).block_on(async {
            for worker in [true, false] {
                for case in ScopeAdmissionCase::cases() {
                    let (trace, options, token) = case.setup();
                    let client = open_async(&trace, worker).await;
                    if case.recipe {
                        case.check_report(
                            client
                                .capture_channels_bounded(&case.plan(options), token)
                                .await
                                .unwrap(),
                        );
                    } else {
                        let owner = client
                            .reserve(BoundedScopeCapturePlan::REQUIRED_OPERATIONS, options, token)
                            .unwrap();
                        let scope = owner.as_oscilloscope();
                        scope.single().await.unwrap();
                        case.check_failure(owner.try_invoke(case.request()).await.unwrap_err());
                        assert_eq!(
                            scope.capture_waveform(1).await.unwrap_err().kind,
                            ErrorKind::UnsupportedOperation
                        );
                    }
                    case.check(&trace, client.snapshot());
                    client.close(false).await.unwrap();
                }
            }
        });
    }
    #[test]
    fn pulse_width_configuration_async_and_worker_preserve_epoch_guards() {
        runtime(true).block_on(async {
            for mode in [ExecutionMode::WorkerAsync, ExecutionMode::NativeAsync] {
                let t = Arc::new(Trace::default());
                let client = open_async(&t, mode == ExecutionMode::WorkerAsync).await;
                let opened = pulse_requirements(mode)
                    .evaluate_opened_async(&client, None)
                    .unwrap();
                assert!(!opened.has_known_failure() && !opened.has_unknown());
                {
                    let owner = client.reserve(PULSE_SEQUENCE, options(), stop()).unwrap();
                    let scope = owner.as_oscilloscope();
                    let configure = || {
                        scope.configure_pulse_width_trigger(
                            PulseTriggerSource::Channel2,
                            PulsePolarity::Negative,
                            PulseWidthCondition::ShorterThan,
                            0.012,
                            -0.75,
                            0.000001,
                        )
                    };
                    assert_eq!(configure().await.unwrap().value, 0.0120001);
                    assert!(scope.capture_waveform(2).await.is_err());
                    scope.single().await.unwrap();
                    assert!(configure().await.is_err());
                    scope.wait_single().await.unwrap();
                    assert!(configure().await.is_err());
                    scope.capture_waveform(2).await.unwrap();
                    owner.complete().unwrap();
                    assert_eq!(calls(&t), PULSE_SEQUENCE);
                }
                client.close(false).await.unwrap();
            }
        });
    }
    #[test]
    fn owned_scope_poll_in_async_and_worker_modes() {
        for worker in [false, true] {
            runtime(true).block_on(async {
                for mode in ["abort", "ready", "malformed"] {
                    let t = Arc::new(Trace::default());
                    t.not_ready.store(1, Ordering::Release);
                    let c = open_async(&t, worker).await;
                    {
                        let owner = c
                            .reserve(
                                [
                                    CatalogOperation::OscilloscopeSingle,
                                    CatalogOperation::OscilloscopePollSingle,
                                    CatalogOperation::OscilloscopeAbortAcquisition,
                                    CatalogOperation::OscilloscopeCaptureWaveform,
                                ],
                                options(),
                                stop(),
                            )
                            .unwrap();
                        let scope = owner.as_oscilloscope();
                        scope.single().await.unwrap();
                        assert!(!scope.poll_single().await.unwrap());
                        assert!(scope.capture_waveform(1).await.is_err());
                        assert_eq!(calls(&t).len(), 2);
                        if mode == "malformed" {
                            t.invalid_status.store(true, Ordering::Release);
                            assert!(scope.poll_single().await.is_err());
                            assert!(scope.capture_waveform(1).await.is_err());
                            assert!(owner.complete().is_err());
                            assert_eq!(calls(&t).len(), 3);
                            assert_eq!(c.snapshot().health, ClientHealth::Quarantined);
                        } else {
                            if mode == "abort" {
                                scope.abort_acquisition().await.unwrap();
                                assert!(scope.capture_waveform(1).await.is_err());
                                assert_eq!(calls(&t).len(), 3);
                            } else {
                                assert!(scope.poll_single().await.unwrap());
                                scope.capture_waveform(1).await.unwrap();
                                assert_eq!(calls(&t).len(), 4);
                            }
                            owner.complete().unwrap();
                            assert_eq!(c.snapshot().backend, BackendOwnership::None);
                        }
                    }
                    c.close(false).await.unwrap();
                }
            });
        }
    }
    #[test]
    fn finite_recipes_execute_in_worker_and_native_and_close_resources() {
        for worker in [false, true] {
            runtime(true).block_on(async {
                let t = Arc::new(Trace::default());
                let c = open_async(&t, worker).await;
                let scope = c.capture_channels(&super::scope(), stop()).await.unwrap();
                assert_eq!(scope.require_complete().unwrap().channels.len(), 2);
                assert_eq!(scope.final_state.backend, BackendOwnership::None);
                let polling = c
                    .poll_voltage_dc(
                        &DcPollingPlan::new(3, Duration::from_millis(1), true, true, options())
                            .unwrap(),
                        stop(),
                    )
                    .await
                    .unwrap();
                assert_eq!(polling.require_complete().unwrap().observations.len(), 3);
                assert_eq!(
                    polling.cleanup[0].disposition,
                    CleanupDisposition::Succeeded
                );
                t.not_ready.store(1, Ordering::Release);
                let zero = c.capture_zero_span(&super::zero(), stop()).await.unwrap();
                assert!(zero.require_complete().is_ok());
                if worker {
                    assert!(zero
                        .dispatches
                        .iter()
                        .all(|d| d.runtime_generation.is_some() && d.provider_terminal));
                }
                c.close(false).await.unwrap();
                assert_eq!(t.closes.load(Ordering::Acquire), 1);
            });
        }
    }
    #[test]
    fn worker_retained_begin_success_after_cancellation_admits_fresh_end() {
        runtime(true).block_on(async {
            let t = Arc::new(Trace::default());
            let c = open_async(&t, true).await;
            let token = stop();
            let cancelled = token.clone();
            *t.hook.lock().unwrap() = Some(Arc::new(move |request| {
                if matches!(request, CatalogRequest::DmmBeginVoltageDcPolling { .. }) {
                    cancelled.cancel();
                }
            }));
            let report = c
                .poll_voltage_dc(
                    &DcPollingPlan::new(2, Duration::ZERO, true, true, options()).unwrap(),
                    token,
                )
                .await
                .unwrap();
            assert_eq!(report.termination, WorkflowTermination::Cancelled);
            assert_eq!(
                calls(&t),
                vec![
                    CatalogOperation::DmmBeginVoltageDcPolling,
                    CatalogOperation::DmmEndVoltageDcPolling
                ]
            );
            assert_eq!(report.cleanup[0].disposition, CleanupDisposition::Succeeded);
            assert_eq!(report.final_state.backend, BackendOwnership::None);
            assert_eq!(report.final_state.health, ClientHealth::Idle);
            assert!(
                report.dispatches[0].caller_cancellation && report.dispatches[0].value_validated
            );
            c.close(false).await.unwrap();
        });
    }
    #[test]
    fn dropped_native_call_stops_actual_provider_before_permit_releases_and_never_unlocks() {
        runtime(true).block_on(async {
            let t = Arc::new(Trace::default());
            let c = open_async(&t, false).await;
            t.native_pending.store(true, Ordering::Release);
            let token = stop();
            let mut call = Box::pin(c.try_invoke(CatalogRequest::SwitchOpenAll, &token));
            assert!(poll_once(call.as_mut()).is_pending());
            assert_eq!(t.native_active.load(Ordering::Acquire), 1);
            drop(call);
            assert_eq!(t.native_active.load(Ordering::Acquire), 0);
            assert_eq!(c.snapshot().health, ClientHealth::Quarantined);
            assert!(!c.snapshot().call_active);
            assert!(c
                .try_invoke(CatalogRequest::SwitchOpenAll, &stop())
                .await
                .is_err());
            c.close(false).await.unwrap();
            assert_eq!(t.closes.load(Ordering::Acquire), 1);
        });
    }
    #[test]
    fn dropped_worker_call_keeps_actual_receipt_and_active_fence_until_drain() {
        runtime(true).block_on(async {
            let t = Arc::new(Trace::default());
            let c = open_async(&t, true).await;
            let (started, seen) = std::sync::mpsc::channel();
            let (release, proceed) = std::sync::mpsc::channel();
            let proceed = Mutex::new(proceed);
            *t.hook.lock().unwrap() = Some(Arc::new(move |_| {
                started.send(()).unwrap();
                proceed
                    .lock()
                    .unwrap()
                    .recv_timeout(Duration::from_secs(5))
                    .unwrap();
            }));
            let token = stop();
            let mut call = Box::pin(c.try_invoke(CatalogRequest::SwitchOpenAll, &token));
            assert!(poll_once(call.as_mut()).is_pending());
            seen.recv_timeout(Duration::from_secs(5)).unwrap();
            assert_eq!(
                c.drain_pending().await.unwrap_err().code,
                WorkflowErrorCode::Busy
            );
            drop(call);
            assert_eq!(c.snapshot().health, ClientHealth::Quarantined);
            assert!(c.snapshot().call_active);
            let mut first_drain = Box::pin(c.drain_pending());
            assert!(poll_once(first_drain.as_mut()).is_pending());
            assert_eq!(
                c.drain_pending().await.unwrap_err().code,
                WorkflowErrorCode::Busy
            );
            drop(first_drain); // detach just this waiter, keep the retained receipt
            release.send(()).unwrap();
            let receipt = c.drain_pending().await.unwrap().unwrap();
            assert!(
                receipt.value_validated && receipt.provider_terminal && receipt.caller_cancellation
            );
            assert!(!c.snapshot().call_active);
            assert_eq!(c.snapshot().health, ClientHealth::Quarantined);
            *t.hook.lock().unwrap() = None;
            c.retire_owned_state(true, &stop()).await.unwrap();
            assert_eq!(c.snapshot().health, ClientHealth::Idle);
            c.close(false).await.unwrap();
        });
    }
    #[test]
    fn rejected_zero_span_metadata_retains_quarantine_in_both_async_modes() {
        for worker in [false, true] {
            runtime(true).block_on(async {
                let t = Arc::new(Trace::default());
                let signal = t.clone();
                *t.hook.lock().unwrap() = Some(Arc::new(move |request| {
                    if matches!(
                        request,
                        CatalogRequest::SpectrumAnalyzerFetchCompletedTimeTrace
                    ) {
                        signal.settings.lock().unwrap().sweep = 2.0;
                    }
                }));
                let c = open_async(&t, worker).await;
                let report = c.capture_zero_span(&super::zero(), stop()).await.unwrap();
                assert_eq!(report.termination, WorkflowTermination::Failed);
                assert!(
                    report.completed_value.is_none()
                        && report.partial_prefix.is_none()
                        && report.rejected_data.is_some()
                );
                assert_eq!(report.final_state.backend, BackendOwnership::SweepConsumed);
                assert_eq!(report.final_state.health, ClientHealth::Quarantined);
                let before = calls(&t).len();
                assert_eq!(
                    c.try_invoke(CatalogRequest::SwitchOpenAll, &stop())
                        .await
                        .unwrap_err()
                        .code,
                    WorkflowErrorCode::Quarantined
                );
                assert_eq!(calls(&t).len(), before);
                c.close(false).await.unwrap();
            });
        }
    }
    #[test]
    fn cancelled_zero_span_suppresses_late_trace_in_both_modes() {
        for worker in [false, true] {
            runtime(true).block_on(async{let t=Arc::new(Trace::default());let c=open_async(&t,worker).await;let token=stop();let cancelled=token.clone();*t.hook.lock().unwrap()=Some(Arc::new(move|request|if matches!(request,CatalogRequest::SpectrumAnalyzerFetchCompletedTimeTrace){cancelled.cancel();}));let report=c.capture_zero_span(&super::zero(),token).await.unwrap();assert_eq!(report.termination,WorkflowTermination::Cancelled);assert!(report.completed_value.is_none()&&report.partial_prefix.is_none()&&report.rejected_data.is_none());assert_eq!(calls(&t).iter().filter(|o|**o==CatalogOperation::SpectrumAnalyzerFetchCompletedTimeTrace).count(),1);c.close(false).await.unwrap();});
        }
    }
    #[test]
    fn default_delay_without_timer_is_typed_error_not_unwind() {
        runtime(false).block_on(async {
            let result = MonotonicWorkflowClock
                .delay_async(
                    Duration::from_millis(1),
                    WorkflowCancellation::explicit(stop()),
                )
                .await;
            assert_eq!(
                result.unwrap_err().driver.unwrap().kind,
                ErrorKind::UnsupportedExecutionMode
            );
        });
    }
    #[test]
    fn native_rejects_explicit_blocking_view_before_io() {
        runtime(true).block_on(async {
            let t = Arc::new(Trace::default());
            let c = open_async(&t, false).await;
            assert_eq!(
                c.invoke_blocking(CatalogRequest::SwitchOpenAll, &stop())
                    .unwrap_err()
                    .driver
                    .unwrap()
                    .kind,
                ErrorKind::UnsupportedExecutionMode
            );
            assert!(calls(&t).is_empty());
            c.close(false).await.unwrap();
        });
    }
}

#[derive(Default)]
struct TestClock {
    nanos: std::sync::atomic::AtomicU64,
    delays: AtomicUsize,
    on_delay: Mutex<Option<Arc<dyn Fn() + Send + Sync>>>,
    on_read: Mutex<Option<Arc<dyn Fn() + Send + Sync>>>,
}
impl WorkflowClock for TestClock {
    fn now(&self) -> Duration {
        let hook = self.on_read.lock().unwrap().clone();
        if let Some(hook) = hook {
            hook();
        }
        Duration::from_nanos(self.nanos.load(Ordering::Acquire))
    }
    fn delay(&self, duration: Duration, token: &WorkflowCancellation) -> WorkflowResult<()> {
        token.check()?;
        self.delays.fetch_add(1, Ordering::AcqRel);
        self.nanos
            .fetch_add(duration.as_nanos() as u64, Ordering::AcqRel);
        let hook = self.on_delay.lock().unwrap().clone();
        if let Some(hook) = hook {
            hook();
        }
        Ok(())
    }
    #[cfg(feature = "async")]
    fn delay_async<'a>(
        &'a self,
        duration: Duration,
        token: WorkflowCancellation,
    ) -> WorkflowFuture<'a, ()> {
        Box::pin(async move { self.delay(duration, &token) })
    }
}
#[cfg(feature = "async")]
impl InvocationClock for TestClock {
    fn now(&self) -> Result<Duration> {
        Ok(WorkflowClock::now(self))
    }
}
#[test]
fn readiness_count_exhaustion_has_no_unused_delay() {
    let t = Arc::new(Trace::default());
    let c = open(&t);
    t.not_ready.store(100, Ordering::Release);
    let clock = Arc::new(TestClock::default());
    let settings = ZeroSpanSettings {
        carrier_hz: 1000.0,
        input_ohms: 50.0,
        unit: SpectrumAmplitudeUnit::Dbm,
        reference_level: -20.0,
        sweep_seconds: 1.0,
        poll_interval: Duration::from_secs(1),
        max_readiness_queries: 1,
        sweep_time_tolerance_seconds: 0.0,
        ungated_normal_mode_confirmed: true,
        declared_dbm_calibration_impedance_ohms: Some(50.0),
        require_actual_impedance_readback: false,
    };
    let plan = ZeroSpanPlan::new(
        settings,
        WorkflowOptions::with_clock(
            Duration::from_secs(5),
            Duration::from_secs(1),
            clock.clone(),
        )
        .unwrap(),
    )
    .unwrap();
    let report = c.capture_zero_span(&plan, stop()).unwrap();
    assert_eq!(report.termination, WorkflowTermination::Deadline);
    assert_eq!(clock.delays.load(Ordering::Acquire), 0);
    assert_eq!(
        calls(&t)
            .iter()
            .filter(|o| **o == CatalogOperation::SpectrumAnalyzerReadSweepComplete)
            .count(),
        1
    );
    assert!(report.partial_prefix.is_none());
    c.close(false).unwrap();
}
#[cfg(feature = "async")]
#[test]
fn actor_deadline_refloors_timeout_and_refuses_submillisecond_calls() {
    let runtime = tokio::runtime::Builder::new_current_thread()
        .enable_time()
        .build()
        .unwrap();
    runtime.block_on(async {
        let t = Arc::new(Trace::default());
        let h = registry(&t)
            .open_worker(
                &candidate(),
                &Selection::default(),
                &BTreeSet::new(),
                ConnectionOwnership::Owned,
            )
            .await
            .unwrap();
        for (requested, actual) in [(0.0005, None), (0.0015, Some(0.001)), (0.01, Some(0.003))] {
            let clock = Arc::new(TestClock::default());
            if requested == 0.01 {
                clock.nanos.store(7_000_000, Ordering::Release);
            }
            let deadline = InvocationDeadline::new(
                clock,
                Duration::ZERO,
                Duration::from_millis(10),
                Duration::ZERO,
            )
            .unwrap();
            let receipt = h
                .invoke_and_drain_with_deadline(
                    CatalogRequest::SpectrumAnalyzerReadSweepComplete {
                        timeout_seconds: Some(requested),
                    },
                    stop(),
                    deadline,
                )
                .await
                .unwrap();
            if let Some(expected) = actual {
                assert!(receipt.result.is_ok());
                assert_eq!(
                    receipt.actual_request,
                    Some(CatalogRequest::SpectrumAnalyzerReadSweepComplete {
                        timeout_seconds: Some(expected)
                    })
                );
            } else {
                assert!(!receipt.backend_started && receipt.deadline_before_dispatch);
                assert!(receipt.actual_request.is_none());
            }
        }
        h.close(false).await.unwrap();
    });
}
#[cfg(feature = "async")]
#[test]
fn worker_cleanup_rechecks_prerequisite_after_actor_clock_before_contact_admission() {
    let runtime = tokio::runtime::Builder::new_multi_thread()
        .worker_threads(2)
        .enable_time()
        .build()
        .unwrap();
    runtime.block_on(async {
        let a = Arc::new(Trace::default());
        let b = Arc::new(Trace::default());
        let ca = AsyncDeviceClient::open_worker(
            &registry(&a),
            &candidate(),
            &Selection::default(),
            [],
            ConnectionOwnership::Owned,
        )
        .await
        .unwrap();
        let cb = AsyncDeviceClient::open_worker(
            &registry(&b),
            &candidate(),
            &Selection::default(),
            [],
            ConnectionOwnership::Owned,
        )
        .await
        .unwrap();
        let ra = ca
            .reserve(
                [
                    CatalogOperation::DcPowerSupplyOutputEnable,
                    CatalogOperation::DcPowerSupplyOutputStateQuery,
                ],
                options(),
                stop(),
            )
            .unwrap();
        let rb = cb
            .reserve([CatalogOperation::SwitchOpenChannels], options(), stop())
            .unwrap();
        let actor = Arc::new(Mutex::new(None));
        let observe = actor.clone();
        *b.hook.lock().unwrap() = Some(Arc::new(move |_| {
            *observe.lock().unwrap() = Some(std::thread::current().id())
        }));
        rb.try_invoke(CatalogRequest::SwitchOpenChannels {
            channels: ChannelSelection::new([1001]).unwrap(),
        })
        .await
        .unwrap();
        b.calls.lock().unwrap().clear();
        let (paused, seen) = std::sync::mpsc::channel();
        let (resume, release) = std::sync::mpsc::channel();
        let release = Mutex::new(release);
        let clock = Arc::new(TestClock::default());
        *clock.on_read.lock().unwrap() = Some(Arc::new(move || {
            if *actor.lock().unwrap() == Some(std::thread::current().id()) {
                paused.send(()).unwrap();
                release
                    .lock()
                    .unwrap()
                    .recv_timeout(Duration::from_secs(5))
                    .unwrap();
            }
        }));
        let plan = CleanupPlan::new([
            CleanupStep::new(
                "off",
                ca.binding().client_id,
                CleanupAction::DisableDcOutput { channel: 1 },
                true,
                [],
            )
            .unwrap(),
            CleanupStep::new(
                "readback",
                ca.binding().client_id,
                CleanupAction::VerifyDcOutputOff { channel: 1 },
                true,
                ["off".into()],
            )
            .unwrap(),
            CleanupStep::new(
                "contacts",
                cb.binding().client_id,
                CleanupAction::OpenChannels(ChannelSelection::new([1001]).unwrap()),
                true,
                ["readback".into()],
            )
            .unwrap(),
        ])
        .unwrap();
        let options =
            WorkflowOptions::with_clock(Duration::from_secs(10), Duration::from_secs(10), clock)
                .unwrap();
        let (report, ()) = tokio::join!(
            run_cleanup_async(
                &plan,
                [
                    CleanupParticipant::Async(&ra),
                    CleanupParticipant::Async(&rb)
                ],
                options,
                stop()
            ),
            async {
                tokio::task::spawn_blocking(move || {
                    seen.recv_timeout(Duration::from_secs(5)).unwrap()
                })
                .await
                .unwrap();
                ca.close(false).await.unwrap();
                resume.send(()).unwrap();
            }
        );
        let outcomes = report.unwrap();
        assert!(calls(&b).is_empty());
        assert_eq!(outcomes[2].disposition, CleanupDisposition::SkippedUnsafe);
        assert_eq!(
            outcomes[2].dispatch.as_ref().unwrap().backend_started,
            Some(false)
        );
        assert!(outcomes[2]
            .dispatch
            .as_ref()
            .unwrap()
            .actual_request
            .is_none());
        assert_eq!(
            outcomes[2].failure.as_ref().unwrap().code,
            WorkflowErrorCode::PrerequisiteRevoked
        );
        rb.complete().unwrap();
        cb.close(false).await.unwrap();
    });
}

#[test]
fn ambient_stop_during_sync_result_clock_prevents_scope_acceptance_and_series_completion() {
    for scope_capture in [false, true] {
        let t = Arc::new(Trace::default());
        let c = open(&t);
        let token = stop();
        let ambient = token.clone();
        let clock = Arc::new(TestClock::default());
        let observation = t.clone();
        let counter = Arc::new(AtomicUsize::new(0));
        let seen = counter.clone();
        *clock.on_read.lock().unwrap() = Some(Arc::new(move || {
            let calls = calls(&observation);
            if scope_capture {
                if calls.last() == Some(&CatalogOperation::OscilloscopeCaptureWaveform) {
                    ambient.cancel();
                }
            } else if calls.last() == Some(&CatalogOperation::DmmMeasureVoltageDc)
                && seen.fetch_add(1, Ordering::AcqRel) >= 1
            {
                ambient.cancel();
            }
        }));
        let options =
            WorkflowOptions::with_clock(Duration::from_secs(5), Duration::from_secs(1), clock)
                .unwrap();
        let _ambient = token.enter();
        if scope_capture {
            let owner = c
                .reserve(
                    [
                        CatalogOperation::OscilloscopeSingle,
                        CatalogOperation::OscilloscopeWaitSingle,
                        CatalogOperation::OscilloscopeCaptureWaveform,
                    ],
                    options,
                    stop(),
                )
                .unwrap();
            owner
                .try_invoke(CatalogRequest::OscilloscopeSingle)
                .unwrap();
            owner
                .try_invoke(CatalogRequest::OscilloscopeWaitSingle)
                .unwrap();
            assert_eq!(
                owner
                    .try_invoke(CatalogRequest::OscilloscopeCaptureWaveform { channel: 1 })
                    .unwrap_err()
                    .driver
                    .unwrap()
                    .kind,
                ErrorKind::Cancelled
            );
            assert_eq!(
                owner.complete().unwrap_err().code,
                WorkflowErrorCode::Incomplete
            );
        } else {
            let report = c
                .sample_series(
                    &ScalarSeriesPlan::new(
                        CatalogRequest::DmmMeasureVoltageDc { range: None },
                        Unit::Volt,
                        1,
                        Duration::ZERO,
                        options,
                    )
                    .unwrap(),
                    stop(),
                )
                .unwrap();
            assert_eq!(report.termination, WorkflowTermination::Cancelled);
            assert!(report.completed_value.is_none());
            assert!(report.partial_prefix.unwrap().observations.is_empty());
        }
        c.close(false).unwrap();
    }
}
#[test]
fn provider_only_cancellation_or_timeout_is_failure_and_require_complete_preserves_primary() {
    for kind in [
        ErrorKind::CancelledBeforeDispatch,
        ErrorKind::Cancelled,
        ErrorKind::Timeout,
        ErrorKind::Transport,
    ] {
        let t = Arc::new(Trace::default());
        let c = open(&t);
        *t.error_kind.lock().unwrap() = Some(kind);
        let report = c
            .sample_series(
                &ScalarSeriesPlan::new(
                    CatalogRequest::DmmMeasureVoltageDc { range: None },
                    Unit::Volt,
                    1,
                    Duration::ZERO,
                    options(),
                )
                .unwrap(),
                stop(),
            )
            .unwrap();
        assert_eq!(report.termination, WorkflowTermination::Failed);
        assert_eq!(
            report
                .require_complete()
                .unwrap_err()
                .driver
                .as_ref()
                .unwrap()
                .kind,
            kind
        );
        c.close(false).unwrap();
    }
}
#[test]
fn owned_wait_opc_unit_forms_advance_to_completed_epoch_in_sync() {
    for wait in [
        CatalogRequest::SpectrumAnalyzerWaitOpc,
        CatalogRequest::SpectrumAnalyzerWaitOpcWithTimeout { seconds: 1.0 },
    ] {
        let t = Arc::new(Trace::default());
        let c = open(&t);
        let owner = c
            .reserve(
                [
                    CatalogOperation::SpectrumAnalyzerSingleSweep,
                    wait.operation(),
                    CatalogOperation::SpectrumAnalyzerFetchCompletedTimeTrace,
                ],
                options(),
                stop(),
            )
            .unwrap();
        owner
            .try_invoke(CatalogRequest::SpectrumAnalyzerSingleSweep)
            .unwrap();
        owner.try_invoke(wait).unwrap();
        assert_eq!(owner.snapshot().backend, BackendOwnership::SweepComplete);
        owner
            .try_invoke(CatalogRequest::SpectrumAnalyzerFetchCompletedTimeTrace)
            .unwrap();
        owner.complete().unwrap();
        c.close(false).unwrap();
    }
}
#[test]
fn explicitly_empty_fact_maps_are_known_absent_without_open() {
    let t = Arc::new(Trace::default());
    let requirements = WorkflowRequirements::new(
        ExecutionMode::Sync,
        RequirementSet {
            operations: [CatalogOperation::SwitchOpenAll].into(),
            authorities: [HostAuthority::ExclusiveEndpoint].into(),
            message_features: [MessageFeature::RawBinary].into(),
            ..Default::default()
        },
    )
    .unwrap();
    let report = requirements
        .inspect(
            &registry(&t),
            &candidate(),
            &Selection::default(),
            Some(&EndpointFacts {
                operations: Some(Default::default()),
                authorities: Some(Default::default()),
                message_features: Some(Default::default()),
                ..Default::default()
            }),
        )
        .unwrap();
    assert!(report.has_known_failure());
    for f in report
        .findings
        .iter()
        .filter(|f| !f.requirement.starts_with("Mode:"))
    {
        assert_eq!(f.availability, RequirementAvailability::Unavailable);
    }
    assert_eq!(t.opens.load(Ordering::Acquire), 0);
}
#[cfg(feature = "async")]
#[test]
fn local_native_join_failure_is_not_sdk_terminal_and_can_be_retried() {
    use std::future::Future;
    let runtime = tokio::runtime::Builder::new_current_thread()
        .enable_time()
        .build()
        .unwrap();
    let t = Arc::new(Trace::default());
    let c = runtime
        .block_on(AsyncDeviceClient::open_native(
            &registry(&t),
            &candidate(),
            &Selection::default(),
            [],
            ConnectionOwnership::Owned,
        ))
        .unwrap();
    let mut close = Box::pin(c.close(false));
    let result = close
        .as_mut()
        .poll(&mut std::task::Context::from_waker(std::task::Waker::noop()));
    assert!(matches!(result, std::task::Poll::Ready(Err(_))));
    drop(close);
    let receipt = c.close_receipt();
    assert!(!receipt.observed_close_terminal);
    assert!(!receipt.resource.attempt_started);
    assert!(receipt.close_failure.is_none());
    runtime.block_on(c.close(false)).unwrap();
    let receipt = c.close_receipt();
    assert!(receipt.observed_close_terminal && receipt.resource.resource_terminal);
    assert!(receipt.close_failure.is_none());
    assert_eq!(t.closes.load(Ordering::Acquire), 1);
}
#[cfg(feature = "async")]
#[test]
fn worker_blocking_obeys_ambient_stop_before_and_after_actual_dispatch() {
    let runtime = tokio::runtime::Builder::new_current_thread()
        .enable_time()
        .build()
        .unwrap();
    let t = Arc::new(Trace::default());
    let c = runtime
        .block_on(AsyncDeviceClient::open_worker(
            &registry(&t),
            &candidate(),
            &Selection::default(),
            [],
            ConnectionOwnership::Owned,
        ))
        .unwrap();
    let before = stop();
    before.cancel();
    {
        let _ambient = before.enter();
        assert_eq!(
            c.invoke_blocking(CatalogRequest::SwitchOpenAll, &stop())
                .unwrap_err()
                .driver
                .unwrap()
                .kind,
            ErrorKind::CancelledBeforeDispatch
        );
    }
    assert!(calls(&t).is_empty());
    let during = stop();
    let cancelled = during.clone();
    *t.hook.lock().unwrap() = Some(Arc::new(move |_| {
        cancelled.cancel();
        let until = std::time::Instant::now() + Duration::from_secs(5);
        while instrument_api::cancellation::check(false).is_ok() {
            assert!(std::time::Instant::now() < until);
            std::thread::sleep(Duration::from_millis(1));
        }
    }));
    {
        let _ambient = during.enter();
        assert_eq!(
            c.invoke_blocking(CatalogRequest::SwitchOpenAll, &stop())
                .unwrap_err()
                .driver
                .unwrap()
                .kind,
            ErrorKind::Cancelled
        );
    }
    let last = c.snapshot().last_dispatch.unwrap();
    assert!(last.provider_terminal && last.value_validated && last.caller_cancellation);
    runtime.block_on(c.close(false)).unwrap();
}
#[cfg(feature = "async")]
#[test]
fn native_fresh_end_masks_measurement_ambient_and_preserves_committed_cancel_kind() {
    let runtime = tokio::runtime::Builder::new_current_thread()
        .enable_time()
        .build()
        .unwrap();
    let t = Arc::new(Trace::default());
    let c = runtime
        .block_on(AsyncDeviceClient::open_native(
            &registry(&t),
            &candidate(),
            &Selection::default(),
            [],
            ConnectionOwnership::Owned,
        ))
        .unwrap();
    let measurement = stop();
    let ambient = stop();
    let a = ambient.clone();
    let m = measurement.clone();
    let observe = t.clone();
    let clock = Arc::new(TestClock::default());
    *clock.on_read.lock().unwrap() = Some(Arc::new(move || {
        if calls(&observe).last() == Some(&CatalogOperation::DmmPollVoltageDc) {
            m.cancel();
            a.cancel();
        }
    }));
    *t.hook.lock().unwrap() = Some(Arc::new(|_| {
        instrument_api::cancellation::check(false).unwrap()
    }));
    let options =
        WorkflowOptions::with_clock(Duration::from_secs(5), Duration::from_secs(1), clock).unwrap();
    let _outer = ambient.enter();
    let report = runtime
        .block_on(c.poll_voltage_dc(
            &DcPollingPlan::new(1, Duration::ZERO, true, true, options).unwrap(),
            measurement,
        ))
        .unwrap();
    assert_eq!(report.termination, WorkflowTermination::Cancelled);
    assert_eq!(
        report.primary_failure.unwrap().driver.unwrap().kind,
        ErrorKind::Cancelled
    );
    assert_eq!(report.cleanup[0].disposition, CleanupDisposition::Succeeded);
    assert_eq!(
        calls(&t),
        vec![
            CatalogOperation::DmmBeginVoltageDcPolling,
            CatalogOperation::DmmPollVoltageDc,
            CatalogOperation::DmmEndVoltageDcPolling
        ]
    );
    runtime.block_on(c.close(false)).unwrap();
}
#[cfg(feature = "async")]
#[test]
fn owned_wait_unit_forms_work_in_worker_and_native() {
    let runtime = tokio::runtime::Builder::new_current_thread()
        .enable_time()
        .build()
        .unwrap();
    runtime.block_on(async {
        for worker in [false, true] {
            for wait in [
                CatalogRequest::SpectrumAnalyzerWaitOpc,
                CatalogRequest::SpectrumAnalyzerWaitOpcWithTimeout { seconds: 1.0 },
            ] {
                let t = Arc::new(Trace::default());
                let c = if worker {
                    AsyncDeviceClient::open_worker(
                        &registry(&t),
                        &candidate(),
                        &Selection::default(),
                        [],
                        ConnectionOwnership::Owned,
                    )
                    .await
                    .unwrap()
                } else {
                    AsyncDeviceClient::open_native(
                        &registry(&t),
                        &candidate(),
                        &Selection::default(),
                        [],
                        ConnectionOwnership::Owned,
                    )
                    .await
                    .unwrap()
                };
                let owner = c
                    .reserve(
                        [
                            CatalogOperation::SpectrumAnalyzerSingleSweep,
                            wait.operation(),
                            CatalogOperation::SpectrumAnalyzerFetchCompletedTimeTrace,
                        ],
                        options(),
                        stop(),
                    )
                    .unwrap();
                owner
                    .try_invoke(CatalogRequest::SpectrumAnalyzerSingleSweep)
                    .await
                    .unwrap();
                owner.try_invoke(wait).await.unwrap();
                assert_eq!(owner.snapshot().backend, BackendOwnership::SweepComplete);
                owner
                    .try_invoke(CatalogRequest::SpectrumAnalyzerFetchCompletedTimeTrace)
                    .await
                    .unwrap();
                owner.complete().unwrap();
                c.close(false).await.unwrap();
            }
        }
    });
}
#[cfg(feature = "async")]
#[test]
fn unused_queued_deadline_releases_its_clock_after_real_terminal_and_client_drop() {
    use std::{
        future::Future,
        task::{Context, Poll, Wake, Waker},
    };
    struct PausedWake {
        paused: std::sync::mpsc::Sender<()>,
        resume: Mutex<std::sync::mpsc::Receiver<()>>,
        once: AtomicBool,
    }
    impl Wake for PausedWake {
        fn wake(self: Arc<Self>) {
            self.wake_by_ref();
        }
        fn wake_by_ref(self: &Arc<Self>) {
            if self.once.swap(false, Ordering::AcqRel) {
                self.paused.send(()).unwrap();
                self.resume
                    .lock()
                    .unwrap()
                    .recv_timeout(Duration::from_secs(5))
                    .unwrap();
            }
        }
    }
    let runtime = tokio::runtime::Builder::new_current_thread()
        .enable_time()
        .build()
        .unwrap();
    let t = Arc::new(Trace::default());
    let (factory_ready, factory_seen) = std::sync::mpsc::channel();
    let (factory_go, factory_wait) = std::sync::mpsc::channel();
    let factory_wait = Mutex::new(factory_wait);
    *t.on_open.lock().unwrap() = Some(Arc::new(move || {
        factory_ready.send(()).unwrap();
        factory_wait
            .lock()
            .unwrap()
            .recv_timeout(Duration::from_secs(5))
            .unwrap();
    }));
    let (paused, seen) = std::sync::mpsc::channel();
    let (resume, wait) = std::sync::mpsc::channel();
    let waker = Waker::from(Arc::new(PausedWake {
        paused,
        resume: Mutex::new(wait),
        once: AtomicBool::new(true),
    }));
    let r = registry(&t);
    let candidate = candidate();
    let selection = Selection::default();
    let mut opening = Box::pin(AsyncDeviceClient::open_worker(
        &r,
        &candidate,
        &selection,
        [],
        ConnectionOwnership::Owned,
    ));
    assert!(opening
        .as_mut()
        .poll(&mut Context::from_waker(&waker))
        .is_pending());
    factory_seen.recv_timeout(Duration::from_secs(5)).unwrap();
    factory_go.send(()).unwrap();
    seen.recv_timeout(Duration::from_secs(5)).unwrap();
    let c = match opening
        .as_mut()
        .poll(&mut Context::from_waker(Waker::noop()))
    {
        Poll::Ready(Ok(c)) => c,
        _ => panic!("opener value must precede its wake callback"),
    };
    drop(opening);
    let clock = Arc::new(TestClock::default());
    let weak = Arc::downgrade(&clock);
    let owner = c
        .reserve(
            [CatalogOperation::SwitchOpenAll],
            WorkflowOptions::with_clock(
                Duration::from_secs(5),
                Duration::from_secs(1),
                clock.clone(),
            )
            .unwrap(),
            stop(),
        )
        .unwrap();
    drop(clock);
    let mut call = Box::pin(owner.try_invoke(CatalogRequest::SwitchOpenAll));
    assert!(call
        .as_mut()
        .poll(&mut Context::from_waker(Waker::noop()))
        .is_pending());
    drop(call);
    drop(owner);
    c.request_close(false);
    resume.send(()).unwrap();
    runtime.block_on(c.close(false)).unwrap();
    drop(c);
    assert_eq!(t.closes.load(Ordering::Acquire), 1);
    assert!(calls(&t).is_empty());
    assert!(weak.upgrade().is_none());
}

#[test]
fn readiness_quantization_preserves_explicit_ceiling_and_caps_before_scaling() {
    assert_eq!(whole_readiness_milliseconds(1.001).unwrap(), 1001);
    assert_eq!(
        whole_readiness_milliseconds(f64::from_bits(0.003f64.to_bits() - 1)).unwrap(),
        2
    );
    assert_eq!(whole_readiness_milliseconds(f64::MAX).unwrap(), 600000);
    let t = Arc::new(Trace::default());
    let c = open(&t);
    let clock = Arc::new(TestClock::default());
    let owner = c
        .reserve(
            [
                CatalogOperation::SpectrumAnalyzerSingleSweep,
                CatalogOperation::SpectrumAnalyzerReadSweepComplete,
                CatalogOperation::SpectrumAnalyzerWaitOpcWithTimeout,
            ],
            WorkflowOptions::with_clock(Duration::from_millis(2), Duration::from_secs(1), clock)
                .unwrap(),
            stop(),
        )
        .unwrap();
    owner
        .try_invoke(CatalogRequest::SpectrumAnalyzerSingleSweep)
        .unwrap();
    owner
        .try_invoke(CatalogRequest::SpectrumAnalyzerWaitOpcWithTimeout { seconds: 600.0 })
        .unwrap();
    assert_eq!(
        t.calls.lock().unwrap().last(),
        Some(&CatalogRequest::SpectrumAnalyzerWaitOpcWithTimeout { seconds: 0.002 })
    );
    owner.retire_owned_state(true, &stop()).unwrap();
    c.close(false).unwrap();
}
#[test]
fn sync_runtime_terminal_receipt_records_ambient_stop() {
    let t = Arc::new(Trace::default());
    let c = open(&t);
    let ambient = stop();
    let signal = ambient.clone();
    *t.hook.lock().unwrap() = Some(Arc::new(move |_| signal.cancel()));
    let _scope = ambient.enter();
    assert_eq!(
        c.try_invoke(CatalogRequest::SwitchOpenAll, &stop())
            .unwrap_err()
            .driver
            .unwrap()
            .kind,
        ErrorKind::Cancelled
    );
    let receipt = c.snapshot().last_dispatch.unwrap();
    assert!(receipt.caller_cancellation);
    assert_eq!(
        receipt.disposition,
        DispatchDisposition::UncertainAfterDispatch
    );
    c.close(false).unwrap();
}
#[test]
fn custom_sync_delay_receives_combined_host_stop_without_sdk_details() {
    struct CancellingClock(CancellationFlag);
    impl WorkflowClock for CancellingClock {
        fn now(&self) -> Duration {
            Duration::ZERO
        }
        fn delay(&self, _: Duration, stop: &WorkflowCancellation) -> WorkflowResult<()> {
            self.0.cancel();
            stop.check()
        }
        #[cfg(feature = "async")]
        fn delay_async<'a>(
            &'a self,
            duration: Duration,
            stop: WorkflowCancellation,
        ) -> WorkflowFuture<'a, ()> {
            Box::pin(async move { self.delay(duration, &stop) })
        }
    }
    let t = Arc::new(Trace::default());
    let c = open(&t);
    let ambient = stop();
    let _scope = ambient.enter();
    let owner = c
        .reserve(
            [CatalogOperation::SwitchOpenAll],
            WorkflowOptions::with_clock(
                Duration::from_secs(5),
                Duration::from_secs(1),
                Arc::new(CancellingClock(ambient.clone())),
            )
            .unwrap(),
            stop(),
        )
        .unwrap();
    let error = owner.delay(Duration::from_secs(1)).unwrap_err();
    assert_eq!(
        error.driver.unwrap().kind,
        ErrorKind::CancelledBeforeDispatch
    );
    assert!(calls(&t).is_empty());
    drop(owner);
    assert_eq!(c.snapshot().health, ClientHealth::Idle);
    c.close(false).unwrap();
}
#[test]
fn late_stop_during_end_does_not_reclassify_independent_sync_failure() {
    let t = Arc::new(Trace::default());
    let c = open(&t);
    let token = stop();
    let cancelled = token.clone();
    let state = t.clone();
    *t.hook.lock().unwrap() = Some(Arc::new(move |request| match request {
        CatalogRequest::DmmPollVoltageDc => {
            *state.error_kind.lock().unwrap() = Some(ErrorKind::CancelledBeforeDispatch)
        }
        CatalogRequest::DmmEndVoltageDcPolling => {
            *state.error_kind.lock().unwrap() = None;
            cancelled.cancel();
        }
        _ => {}
    }));
    let report = c
        .poll_voltage_dc(
            &DcPollingPlan::new(1, Duration::ZERO, true, true, options()).unwrap(),
            token,
        )
        .unwrap();
    assert_eq!(report.termination, WorkflowTermination::Failed);
    assert_eq!(
        report
            .primary_failure
            .as_ref()
            .unwrap()
            .caller_stop_at_failure,
        Some(false)
    );
    assert_eq!(report.cleanup[0].disposition, CleanupDisposition::Succeeded);
    *t.hook.lock().unwrap() = None;
    c.close(false).unwrap();
}
#[cfg(feature = "async")]
#[test]
fn async_wait_timeouts_are_canonical_and_use_remaining_budget_in_both_modes() {
    let r = tokio::runtime::Builder::new_current_thread()
        .enable_time()
        .build()
        .unwrap();
    r.block_on(async {
        for worker in [false, true] {
            let t = Arc::new(Trace::default());
            let c = if worker {
                AsyncDeviceClient::open_worker(
                    &registry(&t),
                    &candidate(),
                    &Selection::default(),
                    [],
                    ConnectionOwnership::Owned,
                )
                .await
                .unwrap()
            } else {
                AsyncDeviceClient::open_native(
                    &registry(&t),
                    &candidate(),
                    &Selection::default(),
                    [],
                    ConnectionOwnership::Owned,
                )
                .await
                .unwrap()
            };
            let owner = c
                .reserve(
                    [
                        CatalogOperation::SpectrumAnalyzerSingleSweep,
                        CatalogOperation::SpectrumAnalyzerWaitOpcWithTimeout,
                        CatalogOperation::SpectrumAnalyzerReadSweepComplete,
                    ],
                    WorkflowOptions::with_clock(
                        Duration::from_millis(2),
                        Duration::from_secs(1),
                        Arc::new(TestClock::default()),
                    )
                    .unwrap(),
                    stop(),
                )
                .unwrap();
            owner
                .try_invoke(CatalogRequest::SpectrumAnalyzerSingleSweep)
                .await
                .unwrap();
            owner
                .try_invoke(CatalogRequest::SpectrumAnalyzerWaitOpcWithTimeout { seconds: 600.0 })
                .await
                .unwrap();
            assert_eq!(
                t.calls.lock().unwrap().last(),
                Some(&CatalogRequest::SpectrumAnalyzerWaitOpcWithTimeout { seconds: 0.002 })
            );
            owner.retire_owned_state(true, &stop()).await.unwrap();
            c.close(false).await.unwrap();
        }
        let t = Arc::new(Trace::default());
        let h = registry(&t)
            .open_worker(
                &candidate(),
                &Selection::default(),
                &BTreeSet::new(),
                ConnectionOwnership::Owned,
            )
            .await
            .unwrap();
        for (requested, expected) in [
            (1.001, 1.001),
            (f64::from_bits(0.003f64.to_bits() - 1), 0.002),
            (f64::MAX, 2.0),
        ] {
            let deadline = InvocationDeadline::new(
                Arc::new(TestClock::default()),
                Duration::ZERO,
                Duration::from_secs(2),
                Duration::ZERO,
            )
            .unwrap();
            let receipt = h
                .invoke_and_drain_with_deadline(
                    CatalogRequest::SpectrumAnalyzerReadSweepComplete {
                        timeout_seconds: Some(requested),
                    },
                    stop(),
                    deadline,
                )
                .await
                .unwrap();
            assert!(receipt.result.is_ok());
            assert_eq!(
                receipt.actual_request,
                Some(CatalogRequest::SpectrumAnalyzerReadSweepComplete {
                    timeout_seconds: Some(expected)
                })
            );
            assert!(expected <= requested);
        }
        h.close(false).await.unwrap();
    });
}
#[cfg(feature = "async")]
#[test]
fn cloned_receipt_observation_never_samples_or_uses_ambient_cancellation() {
    let r = tokio::runtime::Builder::new_current_thread()
        .enable_time()
        .build()
        .unwrap();
    r.block_on(async {
        let t = Arc::new(Trace::default());
        let h = registry(&t)
            .open_worker(
                &candidate(),
                &Selection::default(),
                &BTreeSet::new(),
                ConnectionOwnership::Owned,
            )
            .await
            .unwrap();
        let job = h
            .start_invoke(CatalogRequest::SwitchOpenAll, stop())
            .unwrap();
        let before = job.terminal().await.unwrap();
        assert!(before.value_validated && !before.caller_cancellation);
        let receipt = job.receipt();
        let probes = Arc::new(AtomicUsize::new(0));
        let count = probes.clone();
        {
            let _unrelated = instrument_api::cancellation::Scope::enter(Arc::new(move || {
                count.fetch_add(1, Ordering::AcqRel);
                true
            }));
            let observed = receipt.terminal_sync().unwrap();
            assert!(observed.value_validated && !observed.caller_cancellation);
        }
        assert_eq!(probes.load(Ordering::Acquire), 0);
        h.close(false).await.unwrap();
    });
}
#[cfg(feature = "async")]
#[test]
fn blocking_host_probe_failure_preserves_already_drained_terminal_evidence() {
    let r = tokio::runtime::Builder::new_current_thread()
        .enable_time()
        .build()
        .unwrap();
    let t = Arc::new(Trace::default());
    let c = r
        .block_on(AsyncDeviceClient::open_worker(
            &registry(&t),
            &candidate(),
            &Selection::default(),
            [],
            ConnectionOwnership::Owned,
        ))
        .unwrap();
    let fault = Arc::new(AtomicBool::new(false));
    let signal = fault.clone();
    *t.hook.lock().unwrap() = Some(Arc::new(move |_| signal.store(true, Ordering::Release)));
    let probe = fault.clone();
    let _scope = instrument_api::cancellation::Scope::enter(Arc::new(move || {
        assert!(
            !probe.load(Ordering::Acquire),
            "expected host stop probe failure"
        );
        false
    }));
    assert_eq!(
        c.invoke_blocking(CatalogRequest::SwitchOpenAll, &stop())
            .unwrap_err()
            .driver
            .unwrap()
            .kind,
        ErrorKind::DriverContractViolation
    );
    let state = c.snapshot();
    assert!(!state.call_active);
    assert_eq!(state.health, ClientHealth::Idle);
    assert!(state.last_dispatch.unwrap().provider_terminal);
    assert!(r.block_on(c.drain_pending()).unwrap().is_none());
    r.block_on(c.close(false)).unwrap();
}
#[cfg(feature = "async")]
#[test]
fn blocking_observer_fault_keeps_actual_provider_error_primary() {
    let r = tokio::runtime::Builder::new_current_thread()
        .enable_time()
        .build()
        .unwrap();
    let t = Arc::new(Trace::default());
    let c = r
        .block_on(AsyncDeviceClient::open_worker(
            &registry(&t),
            &candidate(),
            &Selection::default(),
            [],
            ConnectionOwnership::Owned,
        ))
        .unwrap();
    let fault = Arc::new(AtomicBool::new(false));
    let signal = fault.clone();
    *t.hook.lock().unwrap() = Some(Arc::new(move |_| signal.store(true, Ordering::Release)));
    *t.error_kind.lock().unwrap() = Some(ErrorKind::Transport);
    {
        let probe = fault.clone();
        let _scope = instrument_api::cancellation::Scope::enter(Arc::new(move || {
            assert!(
                !probe.load(Ordering::Acquire),
                "expected host stop probe failure"
            );
            false
        }));
        let error = c
            .invoke_blocking(CatalogRequest::SwitchOpenAll, &stop())
            .unwrap_err();
        assert_eq!(error.driver.as_ref().unwrap().kind, ErrorKind::Transport);
        assert_eq!(
            error.observation_failure.as_ref().unwrap().kind,
            ErrorKind::DriverContractViolation
        );
        assert_eq!(error.into_driver().kind, ErrorKind::Transport);
    }
    assert!(!c.snapshot().call_active);
    assert!(c.snapshot().last_dispatch.unwrap().provider_terminal);
    assert!(r.block_on(c.drain_pending()).unwrap().is_none());
    r.block_on(c.close(false)).unwrap();
}
#[cfg(feature = "async")]
#[test]
fn cleanup_stop_does_not_reclassify_prior_independent_failure_in_async_modes() {
    let r = tokio::runtime::Builder::new_current_thread()
        .enable_time()
        .build()
        .unwrap();
    r.block_on(async {
        for worker in [false, true] {
            let t = Arc::new(Trace::default());
            let c = if worker {
                AsyncDeviceClient::open_worker(
                    &registry(&t),
                    &candidate(),
                    &Selection::default(),
                    [],
                    ConnectionOwnership::Owned,
                )
                .await
                .unwrap()
            } else {
                AsyncDeviceClient::open_native(
                    &registry(&t),
                    &candidate(),
                    &Selection::default(),
                    [],
                    ConnectionOwnership::Owned,
                )
                .await
                .unwrap()
            };
            let token = stop();
            let signal = token.clone();
            let state = t.clone();
            *t.hook.lock().unwrap() = Some(Arc::new(move |request| match request {
                CatalogRequest::DmmPollVoltageDc => {
                    *state.error_kind.lock().unwrap() = Some(ErrorKind::CancelledBeforeDispatch)
                }
                CatalogRequest::DmmEndVoltageDcPolling => {
                    *state.error_kind.lock().unwrap() = None;
                    signal.cancel();
                }
                _ => {}
            }));
            let report = c
                .poll_voltage_dc(
                    &DcPollingPlan::new(1, Duration::ZERO, true, true, options()).unwrap(),
                    token,
                )
                .await
                .unwrap();
            assert_eq!(report.termination, WorkflowTermination::Failed);
            assert_eq!(
                report
                    .primary_failure
                    .as_ref()
                    .unwrap()
                    .caller_stop_at_failure,
                Some(false)
            );
            assert_eq!(report.cleanup[0].disposition, CleanupDisposition::Succeeded);
            *t.hook.lock().unwrap() = None;
            c.close(false).await.unwrap();
        }
    });
}

#[test]
fn zero_span_rejected_metadata_retains_fence_after_consumed_trace() {
    let t = Arc::new(Trace::default());
    let signal = t.clone();
    *t.hook.lock().unwrap() = Some(Arc::new(move |request| {
        if matches!(
            request,
            CatalogRequest::SpectrumAnalyzerFetchCompletedTimeTrace
        ) {
            signal.settings.lock().unwrap().sweep = 2.0;
        }
    }));
    let c = open(&t);
    let report = c.capture_zero_span(&zero(), stop()).unwrap();
    assert_eq!(report.termination, WorkflowTermination::Failed);
    assert!(report.completed_value.is_none() && report.partial_prefix.is_none());
    assert!(report.rejected_data.is_some());
    assert_eq!(report.final_state.backend, BackendOwnership::SweepConsumed);
    assert_eq!(report.final_state.health, ClientHealth::Quarantined);
    let before = calls(&t).len();
    assert_eq!(
        c.try_invoke(CatalogRequest::SwitchOpenAll, &stop())
            .unwrap_err()
            .code,
        WorkflowErrorCode::Quarantined
    );
    assert_eq!(calls(&t).len(), before);
    c.close(false).unwrap();
}

#[test]
fn shared_forward_origin_expires_before_sync_admission_and_future_is_invalid() {
    let trace = Arc::new(Trace::default());
    let client = open(&trace);
    let clock = Arc::new(TestClock::default());
    clock.nanos.store(2_000_000_000, Ordering::Release);
    let options =
        WorkflowOptions::with_clock(Duration::from_secs(1), Duration::from_secs(2), clock).unwrap();
    let plan = |options| {
        ScalarSeriesPlan::new(
            CatalogRequest::DmmMeasureVoltageDc { range: None },
            Unit::Volt,
            1,
            Duration::ZERO,
            options,
        )
        .unwrap()
    };
    assert_eq!(
        client
            .sample_series(
                &plan(options.clone().with_forward_origin(Duration::ZERO)),
                stop()
            )
            .err()
            .expect("forward admission must refuse")
            .code,
        WorkflowErrorCode::Deadline
    );
    assert_eq!(
        client
            .sample_series(
                &plan(options.clone().with_forward_origin(Duration::from_secs(3))),
                stop()
            )
            .err()
            .expect("forward admission must refuse")
            .code,
        WorkflowErrorCode::InvalidPlan
    );
    assert!(trace.calls.lock().unwrap().is_empty());
    assert_eq!(
        client
            .sample_series(&plan(options), stop())
            .unwrap()
            .require_complete()
            .unwrap()
            .observations
            .len(),
        1
    );
    client.close(false).unwrap();
}
#[cfg(feature = "async")]
#[test]
fn shared_forward_origin_expires_before_native_and_worker_admission() {
    let runtime = tokio::runtime::Builder::new_current_thread()
        .enable_time()
        .build()
        .unwrap();
    runtime.block_on(async {
        for worker in [false, true] {
            let trace = Arc::new(Trace::default());
            let registry = registry(&trace);
            let candidate = candidate();
            let selection = Selection::default();
            let client = if worker {
                AsyncDeviceClient::open_worker(
                    &registry,
                    &candidate,
                    &selection,
                    [],
                    ConnectionOwnership::Owned,
                )
                .await
                .unwrap()
            } else {
                AsyncDeviceClient::open_native(
                    &registry,
                    &candidate,
                    &selection,
                    [],
                    ConnectionOwnership::Owned,
                )
                .await
                .unwrap()
            };
            let clock = Arc::new(TestClock::default());
            clock.nanos.store(2_000_000_000, Ordering::Release);
            let options =
                WorkflowOptions::with_clock(Duration::from_secs(1), Duration::from_secs(2), clock)
                    .unwrap();
            let plan = |options| {
                ScalarSeriesPlan::new(
                    CatalogRequest::DmmMeasureVoltageDc { range: None },
                    Unit::Volt,
                    1,
                    Duration::ZERO,
                    options,
                )
                .unwrap()
            };
            assert_eq!(
                client
                    .sample_series(
                        &plan(options.clone().with_forward_origin(Duration::ZERO)),
                        stop()
                    )
                    .await
                    .err()
                    .expect("forward admission must refuse")
                    .code,
                WorkflowErrorCode::Deadline
            );
            assert_eq!(
                client
                    .sample_series(
                        &plan(options.clone().with_forward_origin(Duration::from_secs(3))),
                        stop()
                    )
                    .await
                    .err()
                    .expect("forward admission must refuse")
                    .code,
                WorkflowErrorCode::InvalidPlan
            );
            assert!(trace.calls.lock().unwrap().is_empty());
            assert_eq!(
                client
                    .sample_series(&plan(options), stop())
                    .await
                    .unwrap()
                    .require_complete()
                    .unwrap()
                    .observations
                    .len(),
                1
            );
            client.close(false).await.unwrap();
        }
    });
}

const PULSE_SEQUENCE: [CatalogOperation; 4] = [
    CatalogOperation::OscilloscopeConfigurePulseWidthTrigger,
    CatalogOperation::OscilloscopeSingle,
    CatalogOperation::OscilloscopeWaitSingle,
    CatalogOperation::OscilloscopeCaptureWaveform,
];

fn pulse_requirements(mode: ExecutionMode) -> WorkflowRequirements {
    WorkflowRequirements::new(
        mode,
        RequirementSet {
            operations: PULSE_SEQUENCE.into(),
            ..Default::default()
        },
    )
    .unwrap()
}

#[test]
fn pulse_width_sequence_requires_all_effective_operations_before_configuration() {
    let requirements = pulse_requirements(ExecutionMode::Sync);
    for missing in PULSE_SEQUENCE {
        let t = Arc::new(Trace::default());
        *t.omitted_operation.lock().unwrap() = Some(missing.runtime_operation());
        let passive = requirements
            .inspect(&registry(&t), &candidate(), &Selection::default(), None)
            .unwrap();
        assert!(passive.has_unknown());
        assert_eq!(t.opens.load(Ordering::Acquire), 0);
        let client = open(&t);
        let declared = EndpointFacts {
            operations: Some([(missing, true)].into()),
            ..Default::default()
        };
        let effective = requirements
            .evaluate_opened(&client, Some(&declared))
            .unwrap();
        assert!(effective
            .findings
            .iter()
            .any(|f| f.requirement == format!("Operation:{missing:?}")
                && f.availability == RequirementAvailability::Unavailable));
        let failure = client
            .reserve(PULSE_SEQUENCE, options(), stop())
            .err()
            .unwrap();
        assert_eq!(
            failure.driver.unwrap().kind,
            ErrorKind::UnsupportedOperation
        );
        assert!(calls(&t).is_empty());
        if missing == CatalogOperation::OscilloscopeConfigurePulseWidthTrigger {
            client
                .as_oscilloscope()
                .set_trigger_slope("Positive".into())
                .unwrap();
            client
                .capture_channels(&scope(), stop())
                .unwrap()
                .require_complete()
                .unwrap();
            assert_eq!(
                calls(&t),
                [
                    CatalogOperation::OscilloscopeSetTriggerSlope,
                    CatalogOperation::OscilloscopeSingle,
                    CatalogOperation::OscilloscopeWaitSingle,
                    CatalogOperation::OscilloscopeCaptureWaveform,
                    CatalogOperation::OscilloscopeCaptureWaveform
                ]
            );
        }
    }
}

#[test]
fn pulse_width_configuration_is_owned_and_requires_a_fresh_single() {
    let t = Arc::new(Trace::default());
    let client = open(&t);
    let owner = client.reserve(PULSE_SEQUENCE, options(), stop()).unwrap();
    let scope = owner.as_oscilloscope();
    let configure = || {
        scope.configure_pulse_width_trigger(
            PulseTriggerSource::Channel2,
            PulsePolarity::Negative,
            PulseWidthCondition::ShorterThan,
            0.012,
            -0.75,
            0.000001,
        )
    };
    assert!(client
        .as_oscilloscope()
        .configure_pulse_width_trigger(
            PulseTriggerSource::Channel1,
            PulsePolarity::Positive,
            PulseWidthCondition::LongerThan,
            0.010,
            0.5,
            0.
        )
        .is_err());
    assert_eq!(configure().unwrap().value, 0.0120001);
    assert_eq!(client.snapshot().backend, BackendOwnership::None);
    assert!(scope.capture_waveform(2).is_err());
    scope.single().unwrap();
    assert!(configure().is_err());
    scope.wait_single().unwrap();
    assert!(configure().is_err());
    scope.capture_waveform(2).unwrap();
    owner.complete().unwrap();
    assert_eq!(calls(&t), PULSE_SEQUENCE);
}

#[test]
fn pulse_width_reconfiguration_after_verified_stop_requires_rearming() {
    use CatalogOperation::{
        OscilloscopeAbortAcquisition as Abort, OscilloscopeCaptureWaveform as Capture,
        OscilloscopeConfigurePulseWidthTrigger as Configure, OscilloscopePollSingle as Poll,
        OscilloscopeSingle as Single,
    };
    let t = Arc::new(Trace::default());
    t.not_ready.store(1, Ordering::Release);
    let client = open(&t);
    let owner = client
        .reserve([Configure, Single, Poll, Abort, Capture], options(), stop())
        .unwrap();
    let scope = owner.as_oscilloscope();
    let program = || {
        scope.configure_pulse_width_trigger(
            PulseTriggerSource::Channel2,
            PulsePolarity::Negative,
            PulseWidthCondition::ShorterThan,
            0.012,
            -0.75,
            0.000001,
        )
    };
    program().unwrap();
    scope.single().unwrap();
    assert!(!scope.poll_single().unwrap());
    assert!(program().is_err());
    scope.abort_acquisition().unwrap();
    program().unwrap();
    assert!(scope.capture_waveform(2).is_err());
    scope.single().unwrap();
    assert!(scope.poll_single().unwrap());
    scope.capture_waveform(2).unwrap();
    owner.complete().unwrap();
    assert_eq!(
        calls(&t),
        [Configure, Single, Poll, Abort, Configure, Single, Poll, Capture]
    );
}

#[derive(Clone, Copy, Debug)]
struct ScopeAdmissionCase {
    operation: CatalogOperation,
    recipe: bool,
    cancel: bool,
    expire: bool,
}
impl ScopeAdmissionCase {
    fn cases() -> impl Iterator<Item = Self> {
        use CatalogOperation::*;
        [
            (OscilloscopePollSingle, false),
            (OscilloscopeAbortAcquisition, false),
            (OscilloscopeAbortAcquisition, true),
        ]
        .into_iter()
        .flat_map(|(operation, recipe)| {
            [(true, false), (false, true), (true, true)]
                .into_iter()
                .map(move |(cancel, expire)| Self {
                    operation,
                    recipe,
                    cancel,
                    expire,
                })
        })
    }
    fn setup(self) -> (Arc<Trace>, WorkflowOptions, CancellationFlag) {
        let trace = Arc::new(Trace::default());
        let clock = Arc::new(TestClock::default());
        clock.nanos.store(500_000_000, Ordering::Release);
        let options = WorkflowOptions::with_clock(
            Duration::from_secs(1),
            Duration::from_secs(1),
            clock.clone(),
        )
        .unwrap()
        .with_forward_origin(Duration::ZERO);
        if self.recipe {
            trace.not_ready.store(2, Ordering::Release);
        }
        let token = stop();
        let signal = token.clone();
        let weak = Arc::downgrade(&trace);
        *trace.on_catalog.lock().unwrap() = Some(Arc::new(move || {
            if calls(&weak.upgrade().unwrap()).len() != if self.recipe { 3 } else { 1 } {
                return;
            }
            if self.expire {
                clock.nanos.store(1_000_000_000, Ordering::Release);
            }
            if self.cancel {
                signal.cancel();
            }
        }));
        (trace, options, token)
    }
    fn plan(self, options: WorkflowOptions) -> BoundedScopeCapturePlan {
        let capture = ScopeCapturePlan::new([1], [1], options, 100, None, None).unwrap();
        BoundedScopeCapturePlan::new(
            capture,
            Duration::from_millis(20),
            Duration::from_millis(10),
        )
        .unwrap()
    }
    fn request(self) -> CatalogRequest {
        if self.operation == CatalogOperation::OscilloscopePollSingle {
            CatalogRequest::OscilloscopePollSingle
        } else {
            CatalogRequest::OscilloscopeAbortAcquisition
        }
    }
    fn check_report(self, report: WorkflowReport<ScopeAcquisition>) {
        assert!(report.completed_value.is_none());
        assert_eq!(
            report.termination,
            if self.expire {
                WorkflowTermination::Deadline
            } else {
                WorkflowTermination::Cancelled
            },
            "{self:?}"
        );
    }
    fn check_failure(self, error: WorkflowError) {
        if self.expire {
            assert_eq!(error.code, WorkflowErrorCode::Deadline, "{self:?}");
        } else {
            assert_eq!(
                error.driver.unwrap().kind,
                ErrorKind::CancelledBeforeDispatch,
                "{self:?}"
            );
        }
    }
    fn check(self, trace: &Trace, snapshot: ClientSnapshot) {
        use CatalogOperation::*;
        let expected = if self.recipe {
            vec![
                OscilloscopeSingle,
                OscilloscopePollSingle,
                OscilloscopePollSingle,
            ]
        } else {
            vec![OscilloscopeSingle]
        };
        assert_eq!(calls(trace), expected, "{self:?}");
        assert_eq!(snapshot.health, ClientHealth::Quarantined);
        assert_eq!(snapshot.backend, BackendOwnership::ScopePending);
        let receipt = snapshot.last_dispatch.unwrap();
        assert_eq!(receipt.operation, self.operation);
        assert_eq!(receipt.disposition, DispatchDisposition::NeverDispatched);
        assert_eq!(receipt.deadline_before_dispatch, self.expire);
        assert_eq!(receipt.caller_cancellation, self.cancel);
        assert!(receipt.provider_terminal && !receipt.value_validated);
        assert_ne!(receipt.runtime_recovery_required, Some(true));
        assert_eq!(receipt.runtime_admission_attempted, Some(true));
        assert_eq!(receipt.backend_started, Some(false));
        assert_eq!(
            receipt.driver_reported_cancelled_before_dispatch,
            Some(false)
        );
        assert!(receipt.actual_request.is_none());
    }
}
#[test]
fn owned_scope_admission_after_catalog_lookup_sync() {
    for case in ScopeAdmissionCase::cases() {
        let (trace, options, token) = case.setup();
        let client = open(&trace);
        if case.recipe {
            case.check_report(
                client
                    .capture_channels_bounded(&case.plan(options), token)
                    .unwrap(),
            );
        } else {
            let owner = client
                .reserve(
                    BoundedScopeCapturePlan::REQUIRED_OPERATIONS,
                    options,
                    stop(),
                )
                .unwrap();
            let scope = owner.as_oscilloscope();
            scope.single().unwrap();
            {
                let _scope = token.enter();
                case.check_failure(owner.try_invoke(case.request()).unwrap_err());
            }
            assert_eq!(
                scope.capture_waveform(1).unwrap_err().kind,
                ErrorKind::UnsupportedOperation
            );
        }
        case.check(&trace, client.snapshot());
    }
}

#[test]
fn owned_scope_sync_honors_captured_and_call_time_ambient_stop() {
    for captured in [false, true] {
        let trace = Arc::new(Trace::default());
        let client = open(&trace);
        let ambient = stop();
        let owner = {
            let _scope = captured.then(|| ambient.enter());
            client
                .reserve(
                    BoundedScopeCapturePlan::REQUIRED_OPERATIONS,
                    options(),
                    stop(),
                )
                .unwrap()
        };
        let scope = owner.as_oscilloscope();
        scope.single().unwrap();
        ambient.cancel();
        {
            let _scope = (!captured).then(|| ambient.enter());
            assert_eq!(
                scope.poll_single().unwrap_err().kind,
                ErrorKind::CancelledBeforeDispatch
            );
            assert_eq!(
                scope.abort_acquisition().unwrap_err().kind,
                ErrorKind::CancelledBeforeDispatch
            );
        }
        assert_eq!(owner.snapshot().health, ClientHealth::Reserved);
        assert_eq!(owner.snapshot().backend, BackendOwnership::ScopePending);
        assert!(scope.capture_waveform(1).is_err());
        assert_eq!(owner.dispatches().len(), 1);
        drop(owner);
        assert_eq!(calls(&trace), [CatalogOperation::OscilloscopeSingle]);
        assert_eq!(client.snapshot().health, ClientHealth::Quarantined);
        assert_eq!(client.snapshot().backend, BackendOwnership::ScopePending);
    }
}

#[test]
fn owned_scope_sync_late_ambient_stop_quarantines_after_dispatch() {
    for abort in [false, true] {
        let trace = Arc::new(Trace::default());
        let client = open(&trace);
        let owner = client
            .reserve(
                BoundedScopeCapturePlan::REQUIRED_OPERATIONS,
                options(),
                stop(),
            )
            .unwrap();
        let scope = owner.as_oscilloscope();
        scope.single().unwrap();
        let ambient = stop();
        let signal = ambient.clone();
        *trace.hook.lock().unwrap() = Some(Arc::new(move |_| signal.cancel()));
        let failure = {
            let _scope = ambient.enter();
            if abort {
                scope.abort_acquisition().unwrap_err()
            } else {
                scope.poll_single().unwrap_err()
            }
        };
        assert_eq!(failure.kind, ErrorKind::Cancelled);
        let receipt = owner.snapshot().last_dispatch.unwrap();
        assert!(receipt.caller_cancellation && receipt.provider_terminal);
        assert_eq!(
            receipt.disposition,
            DispatchDisposition::UncertainAfterDispatch
        );
        assert_eq!(owner.snapshot().health, ClientHealth::Quarantined);
        assert_eq!(owner.snapshot().backend, BackendOwnership::Unknown);
        assert!(scope.capture_waveform(1).is_err());
        assert_eq!(calls(&trace).len(), 2);
    }
}

#[test]
fn owned_scope_poll_keeps_pending_until_ready_or_explicit_abort() {
    for abort in [true, false] {
        let t = Arc::new(Trace::default());
        t.not_ready.store(2, Ordering::Release);
        let c = open(&t);
        let owner = c
            .reserve(
                [
                    CatalogOperation::OscilloscopeSingle,
                    CatalogOperation::OscilloscopePollSingle,
                    CatalogOperation::OscilloscopeAbortAcquisition,
                    CatalogOperation::OscilloscopeCaptureWaveform,
                ],
                options(),
                stop(),
            )
            .unwrap();
        let scope = owner.as_oscilloscope();
        assert!(scope.poll_single().is_err());
        assert!(scope.abort_acquisition().is_err());
        assert_eq!(calls(&t).len(), 0);
        scope.single().unwrap();
        assert!(c.as_oscilloscope().poll_single().is_err());
        assert!(c.as_oscilloscope().abort_acquisition().is_err());
        assert!(owner.complete().is_err());
        for _ in 0..2 {
            assert!(!scope.poll_single().unwrap());
            assert_eq!(c.snapshot().backend, BackendOwnership::ScopePending);
            assert!(scope.capture_waveform(1).is_err());
        }
        assert_eq!(calls(&t).len(), 3);
        if abort {
            scope.abort_acquisition().unwrap();
            assert_eq!(c.snapshot().backend, BackendOwnership::None);
            assert!(scope.capture_waveform(1).is_err());
            assert!(scope.poll_single().is_err());
            assert_eq!(calls(&t).len(), 4);
        } else {
            assert!(scope.poll_single().unwrap());
            assert_eq!(c.snapshot().backend, BackendOwnership::ScopeComplete);
            assert!(scope.abort_acquisition().is_err());
            assert!(owner.complete().is_err());
            scope.capture_waveform(1).unwrap();
            assert_eq!(calls(&t).len(), 5);
        }
        owner.complete().unwrap();
        assert_eq!(c.snapshot().backend, BackendOwnership::None);
    }
}
fn bounded_scope_plan(clock: Arc<TestClock>) -> BoundedScopeCapturePlan {
    let options =
        WorkflowOptions::with_clock(Duration::from_secs(1), Duration::from_secs(1), clock).unwrap();
    let capture = ScopeCapturePlan::new([1], [1], options, 100, None, None).unwrap();
    BoundedScopeCapturePlan::new(
        capture,
        Duration::from_millis(20),
        Duration::from_millis(10),
    )
    .unwrap()
}
#[test]
fn bounded_scope_requires_poll_and_verified_abort_before_arm_and_preserves_legacy_wait() {
    for missing in [
        CatalogOperation::OscilloscopePollSingle,
        CatalogOperation::OscilloscopeAbortAcquisition,
    ] {
        let t = Arc::new(Trace::default());
        *t.omitted_operation.lock().unwrap() = Some(missing.runtime_operation());
        let plan = bounded_scope_plan(Arc::new(TestClock::default()));
        assert_eq!(plan.capture().channels(), &[1]);
        assert_eq!(plan.poll_window(), Duration::from_millis(20));
        assert_eq!(plan.poll_interval(), Duration::from_millis(10));
        let requirements = plan.requirements(ExecutionMode::Sync).unwrap();
        let passive = requirements
            .inspect(&registry(&t), &candidate(), &Selection::default(), None)
            .unwrap();
        assert!(passive.has_unknown());
        assert_eq!(t.opens.load(Ordering::Acquire), 0);
        let client = open(&t);
        let facts = EndpointFacts {
            operations: Some([(missing, true)].into()),
            ..Default::default()
        };
        let opened = requirements.evaluate_opened(&client, Some(&facts)).unwrap();
        assert!(opened.has_known_failure());
        assert!(opened
            .findings
            .iter()
            .any(|f| f.requirement == format!("Operation:{missing:?}")
                && f.availability == RequirementAvailability::Unavailable));
        let error = client
            .capture_channels_bounded(&plan, stop())
            .err()
            .unwrap();
        assert_eq!(error.driver.unwrap().kind, ErrorKind::UnsupportedOperation);
        assert!(calls(&t).is_empty());
        client
            .capture_channels(&scope(), stop())
            .unwrap()
            .require_complete()
            .unwrap();
        assert_eq!(calls(&t)[1], CatalogOperation::OscilloscopeWaitSingle);
    }
    for (window, interval) in [(0, 0), (10, 0), (10, 11), (5000, 1)] {
        assert!(BoundedScopeCapturePlan::new(
            scope(),
            Duration::from_millis(window),
            Duration::from_millis(interval)
        )
        .is_err());
    }
}
#[test]
fn bounded_scope_plan_limits_poll_count_including_fractional_intervals() {
    let options = WorkflowOptions::new(Duration::from_secs(1001)).unwrap();
    let capture = ScopeCapturePlan::new([1], [1], options, 100, None, None).unwrap();
    let interval = Duration::from_millis(1);
    let window = interval * 1_000_000;
    assert!(BoundedScopeCapturePlan::new(capture.clone(), window, interval).is_ok());
    let over = window + Duration::from_nanos(1);
    assert!(matches!(
        BoundedScopeCapturePlan::new(capture, over, interval),
        Err(e) if e.code == WorkflowErrorCode::InvalidPlan
    ));
}
fn scope_cases() -> impl Iterator<Item = [&'static str; 7]> {
    include_str!("data/scope-acquisition.tsv")
        .lines()
        .skip(1)
        .map(|line| line.split('\t').collect::<Vec<_>>().try_into().unwrap())
}
fn setup_scope_case(
    row: [&'static str; 7],
) -> (Arc<Trace>, BoundedScopeCapturePlan, CancellationFlag) {
    let [case, pending, millis, ..] = row;
    let clock = Arc::new(TestClock::default());
    let plan = if case == "fractional" {
        let options = WorkflowOptions::with_clock(
            Duration::from_secs(1),
            Duration::from_secs(1),
            clock.clone(),
        )
        .unwrap();
        let capture = ScopeCapturePlan::new([1], [1], options, 100, None, None).unwrap();
        BoundedScopeCapturePlan::new(
            capture,
            Duration::from_micros(20_250),
            Duration::from_micros(10_125),
        )
        .unwrap()
    } else if case.contains("outer") && case != "outer-sliver" {
        // After Single at 980 ms, the 1 s workflow budget closes 5 ms
        // earlier than the scope window.
        let plan = bounded_scope_plan(clock.clone());
        BoundedScopeCapturePlan::new(
            plan.capture().clone(),
            Duration::from_millis(25),
            plan.poll_interval(),
        )
        .unwrap()
    } else {
        bounded_scope_plan(clock.clone())
    };
    let t = Arc::new(Trace::default());
    t.not_ready
        .store(pending.parse().unwrap(), Ordering::Release);
    t.invalid_status
        .store(case.starts_with("malformed-"), Ordering::Release);
    let cancellation = stop();
    let weak = Arc::downgrade(&t);
    let time = clock.clone();
    let token = cancellation.clone();
    *t.on_catalog.lock().unwrap() = Some(Arc::new(move || {
        let n = calls(&weak.upgrade().unwrap()).len();
        match (case, n) {
            ("cancel-admission", 2) => token.cancel(),
            ("expired-cancel-admission", 2) => {
                time.nanos.store(20_000_000, Ordering::Release);
                token.cancel();
            }
            ("expired-first", 1) | ("expired-admission", 2) => {
                time.nanos.store(20_000_000, Ordering::Release)
            }
            ("expired-sliver", 2) if time.nanos.load(Ordering::Acquire) < 19_500_000 => {
                time.nanos.store(19_500_000, Ordering::Release)
            }
            ("expired-outer", 2) => time.nanos.store(1_000_000_000, Ordering::Release),
            ("expired-outer-tick", 2) => time.nanos.store(990_000_001, Ordering::Release),
            _ => {}
        }
    }));
    let weak_clock = Arc::downgrade(&clock);
    let weak = Arc::downgrade(&t);
    let token = cancellation.clone();
    *clock.on_delay.lock().unwrap() = Some(Arc::new(move || {
        let time = weak_clock.upgrade().unwrap();
        match case {
            "ready-in-tail" if time.delays.load(Ordering::Acquire) == 1 => {
                assert_eq!(time.nanos.load(Ordering::Acquire), 11_000_000);
                weak.upgrade()
                    .unwrap()
                    .not_ready
                    .store(0, Ordering::Release);
            }
            "cancel-delay" => token.cancel(),
            "cancel-tail" if time.delays.load(Ordering::Acquire) == 2 => token.cancel(),
            "frozen-tail" if time.delays.load(Ordering::Acquire) == 2 => {
                time.nanos.store(19_000_000, Ordering::Release)
            }
            "frozen-delay" => time.nanos.store(0, Ordering::Release),
            "regressed-delay" => time.nanos.store(8_000_000, Ordering::Release),
            "expired-precheck" | "expired-precheck-workflow" => {
                // Delay postcondition, loop decision, then poll admission.
                let reads = AtomicUsize::new(0);
                let weak = Arc::downgrade(&time);
                *time.on_read.lock().unwrap() = Some(Arc::new(move || {
                    if reads.fetch_add(1, Ordering::AcqRel) == 2 {
                        let deadline = if case == "expired-precheck" {
                            20_000_000
                        } else {
                            1_000_000_000
                        };
                        weak.upgrade()
                            .unwrap()
                            .nanos
                            .store(deadline, Ordering::Release);
                    }
                }));
            }
            _ => {}
        }
    }));
    let token = cancellation.clone();
    let weak = Arc::downgrade(&t);
    *t.hook.lock().unwrap() = Some(Arc::new(move |request| {
        let t = weak.upgrade().unwrap();
        if matches!(request, CatalogRequest::OscilloscopePollSingle) && calls(&t).len() == 2 {
            clock.nanos.store(
                millis.parse::<u64>().unwrap() * 1_000_000,
                Ordering::Release,
            );
        }
        if calls(&t).len() == 3 && matches!(request, CatalogRequest::OscilloscopePollSingle) {
            match case {
                "last-sliver" => {
                    clock.nanos.fetch_add(2_000_000, Ordering::AcqRel);
                }
                "outer-sliver" => {
                    clock.nanos.fetch_add(6_000_000, Ordering::AcqRel);
                }
                "outer-late" => clock.nanos.store(1_000_000_000, Ordering::Release),
                "edge-second" => clock.nanos.store(20_000_000, Ordering::Release),
                "late-second" | "late-second-pending" => {
                    clock.nanos.store(21_000_000, Ordering::Release)
                }
                _ => {}
            }
        }
        match (case, request) {
            (name, CatalogRequest::OscilloscopeSingle) if name.contains("outer") => {
                clock.nanos.store(
                    millis.parse::<u64>().unwrap() * 1_000_000,
                    Ordering::Release,
                )
            }
            ("ready-in-tail", CatalogRequest::OscilloscopeAbortAcquisition) => {
                assert_eq!(t.not_ready.load(Ordering::Acquire), 0);
                assert_eq!(clock.nanos.load(Ordering::Acquire), 20_000_000);
            }
            ("last-sliver" | "expired-sliver", CatalogRequest::OscilloscopeAbortAcquisition) => {
                assert_eq!(clock.nanos.load(Ordering::Acquire), 20_000_000)
            }
            ("fractional", CatalogRequest::OscilloscopeAbortAcquisition) => {
                assert_eq!(clock.nanos.load(Ordering::Acquire), 20_250_000)
            }
            ("timeout-poll", CatalogRequest::OscilloscopePollSingle)
            | ("timeout-abort", CatalogRequest::OscilloscopeAbortAcquisition) => {
                *t.error_kind.lock().unwrap() = Some(ErrorKind::Timeout)
            }
            ("cancel-poll", CatalogRequest::OscilloscopePollSingle)
            | ("cancel-abort", CatalogRequest::OscilloscopeAbortAcquisition) => token.cancel(),
            ("late-abort", CatalogRequest::OscilloscopeAbortAcquisition) => {
                clock.nanos.store(1_000_000_000, Ordering::Release)
            }
            _ => {}
        }
    }));
    (t, plan, cancellation)
}
fn assert_scope_case(row: [&str; 7], t: &Trace, report: WorkflowReport<ScopeAcquisition>) {
    let [case, _, _, termination, result, backend, operations] = row;
    let expected = operations
        .split(',')
        .map(|op| format!("Oscilloscope{op}"))
        .collect::<Vec<_>>();
    assert_eq!(
        calls(t)
            .iter()
            .map(|op| format!("{op:?}"))
            .collect::<Vec<_>>(),
        expected,
        "{case}"
    );
    let expired = case.starts_with("expired-");
    let denied: Vec<_> = report
        .dispatches
        .iter()
        .filter(|d| d.disposition == DispatchDisposition::NeverDispatched)
        .collect();
    assert_eq!(
        denied.len(),
        usize::from(expired || case == "cancel-admission"),
        "{case}"
    );
    if let Some(d) = denied.first() {
        assert_eq!(d.operation, CatalogOperation::OscilloscopePollSingle);
        assert_eq!(d.deadline_before_dispatch, expired, "{case}");
        assert_eq!(d.caller_cancellation, termination == "Cancelled", "{case}");
        assert_ne!(d.runtime_recovery_required, Some(true), "{case}");
        assert_ne!(d.backend_started, Some(true), "{case}");
        if expired {
            assert_eq!(d.backend_started, Some(false));
            assert_eq!(
                d.runtime_admission_attempted,
                Some(!case.starts_with("expired-precheck")),
                "{case}"
            );
        }
        assert!(d.provider_terminal && !d.value_validated);
    }
    assert_eq!(
        report
            .dispatches
            .iter()
            .filter(|d| d.disposition != DispatchDisposition::NeverDispatched)
            .map(|d| {
                assert!(!d.deadline_before_dispatch);
                d.operation
            })
            .collect::<Vec<_>>(),
        calls(t),
        "{case}"
    );
    assert_eq!(format!("{:?}", report.termination), termination, "{case}");
    assert_eq!(
        format!("{:?}", report.final_state.backend),
        backend,
        "{case}"
    );
    assert!(report.partial_prefix.is_none());
    if termination == "Complete" {
        assert_eq!(report.final_state.health, ClientHealth::Idle);
        assert!(report
            .dispatches
            .iter()
            .all(|d| (d.deadline_before_dispatch || d.value_validated) && d.provider_terminal));
        match report.require_complete().unwrap() {
            ScopeAcquisition::Captured(group) => {
                assert_eq!(result, "Captured");
                assert_eq!(group.channels[0].channel, 1);
            }
            ScopeAcquisition::PendingAborted => assert_eq!(result, "PendingAborted"),
        }
    } else {
        assert!(report.completed_value.is_none());
        assert_eq!(
            report.final_state.health,
            ClientHealth::Quarantined,
            "{case}"
        );
        if result == "InvalidPlan" {
            assert_eq!(
                report.primary_failure.unwrap().code,
                WorkflowErrorCode::InvalidPlan
            );
        } else if termination == "Failed" {
            let kind = report.primary_failure.unwrap().driver.unwrap().kind;
            assert_eq!(format!("{kind:?}"), result, "{case}");
        }
    }
}
#[test]
fn bounded_scope_transcripts_sync() {
    for row in scope_cases() {
        let (t, plan, stop) = setup_scope_case(row);
        let client = open(&t);
        let report = client.capture_channels_bounded(&plan, stop).unwrap();
        assert_scope_case(row, &t, report);
        if row[0] == "pending" {
            let next = client
                .capture_channels_bounded(&plan, CancellationFlag::default())
                .unwrap();
            assert!(matches!(
                next.require_complete(),
                Ok(ScopeAcquisition::Captured(_))
            ));
        }
    }
}

#[test]
fn bounded_scope_default_clock_respects_fractional_delays() {
    let clock = MonotonicWorkflowClock::new();
    let token = WorkflowCancellation::explicit(stop());
    for duration in [Duration::from_micros(1_875), Duration::from_micros(500)] {
        let before = clock.now();
        clock.delay(duration, &token).unwrap();
        assert!(clock.now() - before >= duration);
        #[cfg(feature = "async")]
        tokio::runtime::Builder::new_current_thread()
            .enable_time()
            .build()
            .unwrap()
            .block_on(async {
                let before = clock.now();
                clock.delay_async(duration, token.clone()).await.unwrap();
                assert!(clock.now() - before >= duration);
            });
    }
}

#[test]
fn bounded_scope_sync_records_ambient_cancellation_during_admission() {
    for case in ["cancel-admission", "expired-cancel-admission"] {
        let row = scope_cases().find(|row| row[0] == case).unwrap();
        let (trace, plan, ambient) = setup_scope_case(row);
        let client = open(&trace);
        let _ambient = ambient.enter();
        let report = client.capture_channels_bounded(&plan, stop()).unwrap();
        assert_scope_case(row, &trace, report);
    }
}
