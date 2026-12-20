use instrument_analysis::{counter_delta, dbm_to_dbv, summarize, KnownWrapCount, MissingPolicy};
use instrument_api::{cancellation::CancellationFlag, catalog::*, *};
use instrument_io::{BoundedBytePort, LineOptions, LineSession, PortResult};
use instrument_runtime::{DriverRegistry, Selection};
use instrument_workflows::*;
use std::{
    collections::{BTreeSet, VecDeque},
    sync::{
        atomic::{AtomicUsize, Ordering},
        Arc,
    },
    time::Duration,
};

fn quantity(value: f64) -> Quantity {
    Quantity {
        value,
        unit: Unit::Volt,
        status: MeasurementStatus::Valid,
    }
}
fn operations() -> BTreeSet<Operation> {
    [CatalogOperation::DmmMeasureVoltageDc, CatalogOperation::DmmBeginVoltageDcPolling,
     CatalogOperation::DmmPollVoltageDc, CatalogOperation::DmmEndVoltageDcPolling,
     CatalogOperation::OscilloscopeConfigurePulseWidthTrigger,
     CatalogOperation::OscilloscopePollSingle, CatalogOperation::OscilloscopeAbortAcquisition,
     CatalogOperation::OscilloscopeSingle, CatalogOperation::OscilloscopeWaitSingle, CatalogOperation::OscilloscopeCaptureWaveform,
     CatalogOperation::SpectrumAnalyzerSetReferenceLevel, CatalogOperation::SpectrumAnalyzerSetInputImpedance,
     CatalogOperation::SpectrumAnalyzerSetCenterFrequency, CatalogOperation::SpectrumAnalyzerSetSpan,
     CatalogOperation::SpectrumAnalyzerSetSweepTime, CatalogOperation::SpectrumAnalyzerSingleSweep,
     CatalogOperation::SpectrumAnalyzerReadSweepComplete, CatalogOperation::SpectrumAnalyzerFetchCompletedTimeTrace]
        .into_iter().map(CatalogOperation::runtime_operation).collect()
}
fn candidate() -> Candidate {
    Candidate {
        endpoint: Endpoint {
            scheme: "opaque".into(),
            address: "helper-proof".into(),
        },
        identity: Identity {
            manufacturer: Some("Example".into()),
            model: Some("Helper".into()),
            ..Default::default()
        },
    }
}
fn registry(closes: Arc<AtomicUsize>) -> DriverRegistry {
    DriverRegistry::new([Arc::new(Factory(closes)) as Arc<dyn DriverFactory>]).unwrap()
}
fn options() -> WorkflowOptions {
    WorkflowOptions::new(Duration::from_secs(10)).unwrap()
}
fn scalar() -> ScalarSeriesPlan {
    ScalarSeriesPlan::new(
        CatalogRequest::DmmMeasureVoltageDc { range: None },
        Unit::Volt,
        2,
        Duration::ZERO,
        options(),
    )
    .unwrap()
}
fn polling() -> DcPollingPlan {
    DcPollingPlan::new(3, Duration::ZERO, true, true, options()).unwrap()
}
fn scope() -> ScopeCapturePlan {
    ScopeCapturePlan::new([1, 2], [1, 2], options(), 1000000, None, None).unwrap()
}
#[derive(Default)]
struct ScopeClock(AtomicUsize);
impl WorkflowClock for ScopeClock {
    fn now(&self) -> Duration {
        Duration::from_millis(self.0.load(Ordering::Acquire) as u64)
    }
    fn delay(&self, duration: Duration, stop: &WorkflowCancellation) -> WorkflowResult<()> {
        stop.check()?;
        self.0.fetch_add(duration.as_millis() as usize, Ordering::AcqRel);
        Ok(())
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
fn bounded_scope() -> BoundedScopeCapturePlan {
    let options = WorkflowOptions::with_clock(
        Duration::from_secs(1),
        Duration::from_secs(1),
        Arc::new(ScopeClock::default()),
    ).unwrap();
    BoundedScopeCapturePlan::new(
        ScopeCapturePlan::new([1], [1], options, 100, None, None).unwrap(),
        Duration::from_millis(10),
        Duration::from_millis(10),
    ).unwrap()
}
fn zero() -> ZeroSpanPlan {
    ZeroSpanPlan::new(
        ZeroSpanSettings {
            carrier_hz: 1000.0,
            input_ohms: 1000000.0,
            unit: SpectrumAmplitudeUnit::Dbv,
            reference_level: 0.0,
            sweep_seconds: 1.0,
            poll_interval: Duration::from_millis(1),
            max_readiness_queries: 10,
            sweep_time_tolerance_seconds: 0.0,
            ungated_normal_mode_confirmed: true,
            declared_dbm_calibration_impedance_ohms: None,
            require_actual_impedance_readback: false,
        },
        options(),
    )
    .unwrap()
}
fn stop() -> CancellationFlag {
    CancellationFlag::default()
}
fn main() {
    assert_eq!(Unit::Ohm.symbol(), "Ohm");
    assert_eq!(Unit::Percent.symbol(), "%");
    assert_eq!(Unit::ConfiguredDmm.symbol(), "Unknown");
    let summary = summarize(
        [quantity(1.0), quantity(3.0)],
        Unit::Volt,
        MissingPolicy::Reject,
    )
    .unwrap();
    assert_eq!(summary.mean, 2.0);
    assert_eq!(summary.population_standard_deviation, 1.0);
    assert!((summary.rms - 5f64.sqrt()).abs() < 1e-14);
    assert_eq!(counter_delta(250, 3, 8, KnownWrapCount::One).unwrap(), 9);
    assert!((dbm_to_dbv(0.0, 50.0).unwrap().value + 13.010299956639813).abs() < 1e-12);
    let byte_closes = Arc::new(AtomicUsize::new(0));
    let mut line = LineSession::owned(
        Bytes::new(byte_closes.clone()),
        LineOptions {
            maximum_request_bytes: 128,
            maximum_reply_bytes: 512,
            one_reply_per_request: true,
        },
    )
    .unwrap();
    assert_eq!(
        line.exchange("PING", Duration::from_secs(1), &stop())
            .unwrap(),
        "PONG"
    );
    line.join_close().unwrap();
    assert_eq!(byte_closes.load(Ordering::Acquire), 1);
    let closes = Arc::new(AtomicUsize::new(0));
    let r = registry(closes.clone());
    let client = SyncDeviceClient::open(
        &r,
        &candidate(),
        &Selection::default(),
        [],
        ConnectionOwnership::Owned,
    )
    .unwrap();
    assert_eq!(
        client
            .sample_series(&scalar(), stop())
            .unwrap()
            .require_complete()
            .unwrap()
            .observations
            .len(),
        2
    );
    assert_eq!(
        client
            .poll_voltage_dc(&polling(), stop())
            .unwrap()
            .require_complete()
            .unwrap()
            .observations
            .len(),
        3
    );
    assert_eq!(
        client
            .capture_channels(&scope(), stop())
            .unwrap()
            .require_complete()
            .unwrap()
            .channels
            .len(),
        2
    );
    let observed = client.as_oscilloscope().configure_pulse_width_trigger(
        PulseTriggerSource::Channel2, PulsePolarity::Negative, PulseWidthCondition::ShorterThan,
        0.012, -0.75, 0.000001,
    ).unwrap();
    assert_eq!(observed, Quantity { value: 0.0120001, unit: Unit::Second, status: MeasurementStatus::Valid });
    println!("PASS pulse width sync verified threshold");
    let bounded = bounded_scope();
    let pending = client.capture_channels_bounded(&bounded, stop()).unwrap();
    assert!(matches!(pending.require_complete(), Ok(ScopeAcquisition::PendingAborted)));
    let fresh = client.capture_channels_bounded(&bounded, stop()).unwrap();
    assert!(matches!(fresh.require_complete(), Ok(ScopeAcquisition::Captured(g)) if g.channels.len() == 1));
    println!("PASS bounded scope sync verified stop and fresh capture");
    assert_eq!(
        client
            .capture_zero_span(&zero(), stop())
            .unwrap()
            .require_complete()
            .unwrap()
            .backend_reported
            .amplitude_unit,
        SpectrumAmplitudeUnit::Dbv
    );
    client.close(false).unwrap();
    assert!(client.close_receipt().resource.release_result.as_ref().is_some_and(|r| r.is_ok()));
    assert_eq!(closes.load(Ordering::Acquire), 1);
    #[cfg(feature = "async")]
    asynchronous();
    println!("PASS helper packages: checked line, analysis and owning recipes; no hardware");
}
struct Factory(Arc<AtomicUsize>);
impl DriverFactory for Factory {
    fn descriptor(&self) -> DriverDescriptor {
        DriverDescriptor {
            id: "synthetic.helper".into(),
            contract_major: CONTRACT_MAJOR,
            rules: vec![MatchRule::ExactIdentity {
                scheme: "opaque".into(),
                manufacturer: "Example".into(),
                model: "Helper".into(),
            }],
            operations: operations(),
        }
    }
    fn open(&self, _: &OpenContext<'_>) -> Result<Box<dyn DeviceBackend>> {
        Ok(Box::new(Backend { closes: self.0.clone(), aborted: false }))
    }
    fn execution_modes(&self) -> BTreeSet<ExecutionMode> {
        #[cfg(feature = "async")]
        { [ExecutionMode::Sync, ExecutionMode::WorkerAsync, ExecutionMode::NativeAsync].into() }
        #[cfg(not(feature = "async"))]
        { [ExecutionMode::Sync].into() }
    }
    #[cfg(feature = "async")]
    fn open_worker(&self, _: &OpenContext<'_>) -> Result<Box<dyn WorkerBackend>> {
        Ok(Box::new(Backend { closes: self.0.clone(), aborted: false }))
    }
    #[cfg(feature = "async")]
    fn open_native<'a>(
        &'a self,
        _: &'a OpenContext<'_>,
    ) -> DriverFuture<'a, Box<dyn AsyncDeviceBackend>> {
        Box::pin(
            async move { Ok(Box::new(Backend { closes: self.0.clone(), aborted: false }) as Box<dyn AsyncDeviceBackend>) },
        )
    }
}
struct Backend { closes: Arc<AtomicUsize>, aborted: bool }
impl Backend {
    fn reply(&mut self, request: CatalogRequest) -> Result<CatalogReply> {
        Ok(match request {
            CatalogRequest::DmmMeasureVoltageDc { .. } | CatalogRequest::DmmPollVoltageDc => {
                CatalogReply::Quantity(quantity(2.0))
            }
            CatalogRequest::OscilloscopeConfigurePulseWidthTrigger {
                source: PulseTriggerSource::Channel2,
                polarity: PulsePolarity::Negative,
                condition: PulseWidthCondition::ShorterThan,
                width_seconds, level_volts, maximum_error_seconds,
            } => {
                assert_eq!((width_seconds, level_volts, maximum_error_seconds), (0.012, -0.75, 0.000001));
                CatalogReply::Quantity(Quantity { value: 0.0120001, unit: Unit::Second, status: MeasurementStatus::Valid })
            }
            CatalogRequest::OscilloscopePollSingle => CatalogReply::Boolean(self.aborted),
            CatalogRequest::OscilloscopeAbortAcquisition => {
                self.aborted = true;
                CatalogReply::Unit
            }
            CatalogRequest::OscilloscopeCaptureWaveform { channel } => {
                CatalogReply::CalibratedWaveform(CalibratedWaveform {
                    time_s: vec![0.0, 1.0],
                    volts: vec![channel as f64, channel as f64 + 1.0],
                    representation: WaveformRepresentation::Samples,
                    envelope_bin_duration_s: None,
                })
            }
            CatalogRequest::SpectrumAnalyzerReadSweepComplete { .. } => CatalogReply::Boolean(true),
            CatalogRequest::SpectrumAnalyzerFetchCompletedTimeTrace => {
                CatalogReply::SpectrumTimeTrace(SpectrumTimeTrace {
                    nominal_time_s: vec![0.0, 1.0],
                    amplitudes: vec![-20.0, -30.0],
                    amplitude_unit: SpectrumAmplitudeUnit::Dbv,
                    reported_sweep_time_seconds: 1.0,
                    carrier_hz: 1000.0,
                    time_basis: SpectrumTimeBasis::NominalSweepPositions,
                    resolution_bandwidth_hz: 10.0,
                    video_bandwidth_hz: Some(10.0),
                    video_filter_enabled: Some(true),
                    reference_level: 0.0,
                    db_per_division: 10.0,
                    representation: SpectrumRepresentation::PeakBins,
                    bin_duration_s: 1.0,
                    input_impedance_ohms: Some(1000000.0),
                    dbm_calibration_impedance_ohms: None,
                })
            }
            CatalogRequest::DmmBeginVoltageDcPolling { .. } | CatalogRequest::DmmEndVoltageDcPolling
            | CatalogRequest::OscilloscopeSingle | CatalogRequest::OscilloscopeWaitSingle
            | CatalogRequest::SpectrumAnalyzerSetReferenceLevel { .. } | CatalogRequest::SpectrumAnalyzerSetInputImpedance { .. }
            | CatalogRequest::SpectrumAnalyzerSetCenterFrequency { .. } | CatalogRequest::SpectrumAnalyzerSetSpan { .. }
            | CatalogRequest::SpectrumAnalyzerSetSweepTime { .. } | CatalogRequest::SpectrumAnalyzerSingleSweep => CatalogReply::Unit,
            _ => return Err(DriverError::new(ErrorKind::UnsupportedOperation, "Fixture operation is not implemented")),
        })
    }
}
impl CatalogBackend for Backend {
    fn invoke(&mut self, r: CatalogRequest) -> Result<CatalogReply> {
        self.reply(r)
    }
}
impl DeviceBackend for Backend {
    fn operations(&self) -> BTreeSet<Operation> {
        operations()
    }
    fn catalog(&mut self) -> Option<&mut dyn CatalogBackend> {
        Some(self)
    }
    fn close(&mut self) -> Result<()> {
        self.closes.fetch_add(1, Ordering::AcqRel);
        Ok(())
    }
}
#[cfg(feature = "async")]
impl LocalCatalogBackend for Backend {
    fn invoke(&mut self, r: CatalogRequest) -> Result<CatalogReply> {
        self.reply(r)
    }
}
#[cfg(feature = "async")]
impl WorkerBackend for Backend {
    fn operations(&self) -> BTreeSet<Operation> {
        operations()
    }
    fn catalog(&mut self) -> Option<&mut dyn LocalCatalogBackend> {
        Some(self)
    }
    fn close(&mut self) -> Result<()> {
        DeviceBackend::close(self)
    }
}
#[cfg(feature = "async")]
impl AsyncCatalogBackend for Backend {
    fn invoke_async(&mut self, r: CatalogRequest) -> DriverFuture<'_, CatalogReply> {
        Box::pin(async move {
            tokio::task::yield_now().await;
            self.reply(r)
        })
    }
}
#[cfg(feature = "async")]
impl AsyncDeviceBackend for Backend {
    fn operations(&self) -> BTreeSet<Operation> {
        operations()
    }
    fn catalog(&mut self) -> Option<&mut dyn AsyncCatalogBackend> {
        Some(self)
    }
    fn close(&mut self) -> Result<()> {
        DeviceBackend::close(self)
    }
}
struct Bytes {
    ready: VecDeque<u8>,
    written: Vec<u8>,
    closes: Arc<AtomicUsize>,
}
impl Bytes {
    fn new(closes: Arc<AtomicUsize>) -> Self {
        Self {
            ready: VecDeque::new(),
            written: vec![],
            closes,
        }
    }
}
impl BoundedBytePort for Bytes {
    fn buffered_byte_count(&self) -> PortResult<Option<usize>> {
        Ok(Some(self.ready.len()))
    }
    fn write(&mut self, bytes: &[u8], _: Duration) -> PortResult<usize> {
        let count = bytes.len().min(2);
        self.written.extend_from_slice(&bytes[..count]);
        if self.written.ends_with(b"\n") {
            assert_eq!(self.written, b"PING\n");
            self.ready.extend(b"PONG\r\n");
        }
        Ok(count)
    }
    fn read(&mut self, bytes: &mut [u8], _: Duration) -> PortResult<usize> {
        let count = bytes.len().min(2).min(self.ready.len());
        for b in bytes.iter_mut().take(count) {
            *b = self.ready.pop_front().unwrap();
        }
        Ok(count)
    }
    fn close(&mut self) -> PortResult<()> {
        self.closes.fetch_add(1, Ordering::AcqRel);
        Ok(())
    }
}
#[cfg(feature = "async")]
impl instrument_io::AsyncBoundedBytePort for Bytes {
    fn buffered_byte_count(&self) -> PortResult<Option<usize>> {
        BoundedBytePort::buffered_byte_count(self)
    }
    fn write<'a>(
        &'a mut self,
        b: &'a [u8],
        d: Duration,
        s: instrument_io::PortStop,
    ) -> instrument_io::PortFuture<'a, usize> {
        Box::pin(async move {
            tokio::task::yield_now().await;
            if s.is_cancelled() {
                return Err(instrument_io::PortError {
                    kind: instrument_io::PortErrorKind::Cancelled,
                    message: "stopped".into(),
                });
            }
            BoundedBytePort::write(self, b, d)
        })
    }
    fn read<'a>(
        &'a mut self,
        b: &'a mut [u8],
        d: Duration,
        s: instrument_io::PortStop,
    ) -> instrument_io::PortFuture<'a, usize> {
        Box::pin(async move {
            tokio::task::yield_now().await;
            if s.is_cancelled() {
                return Err(instrument_io::PortError {
                    kind: instrument_io::PortErrorKind::Cancelled,
                    message: "stopped".into(),
                });
            }
            BoundedBytePort::read(self, b, d)
        })
    }
    fn close(&mut self) -> PortResult<()> {
        BoundedBytePort::close(self)
    }
}
#[cfg(feature = "async")]
fn asynchronous() {
    tokio::runtime::Builder::new_current_thread()
        .enable_time()
        .build()
        .unwrap()
        .block_on(async {
            for worker in [false, true] {
                let closes = Arc::new(AtomicUsize::new(0));
                let r = registry(closes.clone());
                let client = if worker {
                    AsyncDeviceClient::open_worker(
                        &r,
                        &candidate(),
                        &Selection::default(),
                        [],
                        ConnectionOwnership::Owned,
                    )
                    .await
                    .unwrap()
                } else {
                    AsyncDeviceClient::open_native(
                        &r,
                        &candidate(),
                        &Selection::default(),
                        [],
                        ConnectionOwnership::Owned,
                    )
                    .await
                    .unwrap()
                };
                assert_eq!(
                    client
                        .sample_series(&scalar(), stop())
                        .await
                        .unwrap()
                        .require_complete()
                        .unwrap()
                        .observations
                        .len(),
                    2
                );
                assert_eq!(
                    client
                        .poll_voltage_dc(&polling(), stop())
                        .await
                        .unwrap()
                        .require_complete()
                        .unwrap()
                        .observations
                        .len(),
                    3
                );
                assert_eq!(
                    client
                        .capture_channels(&scope(), stop())
                        .await
                        .unwrap()
                        .require_complete()
                        .unwrap()
                        .channels
                        .len(),
                    2
                );
                let observed = client.as_oscilloscope().configure_pulse_width_trigger(
                    PulseTriggerSource::Channel2, PulsePolarity::Negative, PulseWidthCondition::ShorterThan,
                    0.012, -0.75, 0.000001,
                ).await.unwrap();
                assert_eq!(observed, Quantity { value: 0.0120001, unit: Unit::Second, status: MeasurementStatus::Valid });
                println!("PASS pulse width async worker={worker} verified threshold");
                let bounded = bounded_scope();
                let pending = client.capture_channels_bounded(&bounded, stop()).await.unwrap();
                assert!(matches!(pending.require_complete(), Ok(ScopeAcquisition::PendingAborted)));
                let fresh = client.capture_channels_bounded(&bounded, stop()).await.unwrap();
                assert!(matches!(fresh.require_complete(), Ok(ScopeAcquisition::Captured(g)) if g.channels.len() == 1));
                println!("PASS bounded scope async worker={worker} verified stop and fresh capture");
                assert!(client
                    .capture_zero_span(&zero(), stop())
                    .await
                    .unwrap()
                    .require_complete()
                    .is_ok());
                client.close(false).await.unwrap();
                assert!(client.close_receipt().resource.release_result.as_ref().is_some_and(|r| r.is_ok()));
                assert_eq!(closes.load(Ordering::Acquire), 1);
            }
            let closes = Arc::new(AtomicUsize::new(0));
            let mut line = instrument_io::AsyncLineSession::owned(
                Bytes::new(closes.clone()),
                LineOptions {
                    maximum_request_bytes: 128,
                    maximum_reply_bytes: 512,
                    one_reply_per_request: true,
                },
            )
            .unwrap();
            assert_eq!(
                line.exchange("PING", Duration::from_secs(1), &stop())
                    .await
                    .unwrap(),
                "PONG"
            );
            line.join_close().unwrap();
            assert_eq!(closes.load(Ordering::Acquire), 1);
        });
}
