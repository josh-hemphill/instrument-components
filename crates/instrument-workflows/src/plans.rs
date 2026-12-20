use crate::{state::err, *};
use instrument_api::catalog::*;
use std::{collections::BTreeSet, time::Duration};
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum CaptureRelationship {
    ExclusiveRecipeOnly,
}
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum AcquisitionEpochEvidence {
    Unknown,
}
#[derive(Debug, Clone)]
pub struct ChannelCapture {
    pub channel: u32,
    pub waveform: CalibratedWaveform,
}
#[derive(Debug, Clone)]
pub struct ScopeCaptureGroup {
    pub channels: Vec<ChannelCapture>,
    pub relationship: CaptureRelationship,
    pub backend_epoch: AcquisitionEpochEvidence,
}
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum MetadataProvenance {
    Unknown,
    HostDeclared,
    BackendReported,
    DriverTracked,
    InstrumentReported,
    IndependentMeasurement,
}
#[derive(Clone)]
pub struct ZeroSpanCapture {
    pub requested: ZeroSpanPlan,
    pub backend_reported: SpectrumTimeTrace,
    pub input_impedance_provenance: MetadataProvenance,
}
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum CleanupDisposition {
    Succeeded,
    Failed,
    SkippedUnsafe,
    Unknown,
}
#[derive(Debug, Clone)]
pub struct CleanupOutcome {
    pub step: String,
    pub attempted: bool,
    pub disposition: CleanupDisposition,
    pub failure: Option<WorkflowError>,
    pub dispatch: Option<DispatchReceipt>,
    pub target_binding: BindingContext,
}
pub struct WorkflowReport<T> {
    pub recipe_id: u64,
    pub termination: WorkflowTermination,
    pub completed_value: Option<T>,
    pub partial_prefix: Option<T>,
    pub rejected_data: Option<T>,
    pub primary_failure: Option<WorkflowError>,
    pub cleanup: Vec<CleanupOutcome>,
    pub final_state: ClientSnapshot,
    pub dispatches: Vec<DispatchReceipt>,
}
impl<T> WorkflowReport<T> {
    pub fn require_complete(&self) -> WorkflowResult<&T> {
        if self.termination == WorkflowTermination::Complete {
            if let Some(value) = &self.completed_value {
                return Ok(value);
            }
        }
        if let Some(failure) = &self.primary_failure {
            return Err(failure.clone());
        }
        Err(err(
            WorkflowErrorCode::Incomplete,
            "partial or rejected recipe data is not a complete result",
        ))
    }
}
pub(crate) fn series(count: usize, delay: Duration) -> WorkflowResult<()> {
    if !(1..=MAX_OBSERVATIONS).contains(&count) || delay > Duration::from_secs(86400) {
        Err(err(
            WorkflowErrorCode::InvalidPlan,
            "series requires 1..1M observations and fixed delay in [0,24h]",
        ))
    } else {
        Ok(())
    }
}
#[derive(Clone)]
pub struct ScalarSeriesPlan {
    pub(crate) request: CatalogRequest,
    pub(crate) unit: Unit,
    pub(crate) count: usize,
    pub(crate) delay: Duration,
    pub(crate) options: WorkflowOptions,
}
impl ScalarSeriesPlan {
    pub fn new(
        request: CatalogRequest,
        unit: Unit,
        count: usize,
        delay_after_completion: Duration,
        options: WorkflowOptions,
    ) -> WorkflowResult<Self> {
        series(count, delay_after_completion)?;
        request.validate()?;
        let metadata = request.operation().metadata();
        if matches!(
            unit,
            Unit::Unknown
                | Unit::ConfiguredDmm
                | Unit::ConfiguredPower
                | Unit::SpectrumLogAmplitude
                | Unit::Temperature
        ) || metadata.result != ReplyKind::Quantity
            || lifecycle_role(request.operation()) != CatalogLifecycleRole::Atomic
            || !physical_unit_matches(metadata.unit, unit)
        {
            return Err(err(
                WorkflowErrorCode::InvalidPlan,
                "series requires atomic quantity request and matching explicit physical unit",
            ));
        }
        Ok(Self {
            request,
            unit,
            count,
            delay: delay_after_completion,
            options,
        })
    }
    pub fn request(&self) -> &CatalogRequest {
        &self.request
    }
    pub fn count(&self) -> usize {
        self.count
    }
    pub fn unit(&self) -> Unit {
        self.unit
    }
}
#[derive(Clone)]
pub struct DcPollingPlan {
    pub(crate) count: usize,
    pub(crate) delay: Duration,
    pub(crate) options: WorkflowOptions,
}
impl DcPollingPlan {
    pub fn new(
        count: usize,
        delay_after_completion: Duration,
        exclusive_control: bool,
        zero_trigger_delay: bool,
        options: WorkflowOptions,
    ) -> WorkflowResult<Self> {
        series(count, delay_after_completion)?;
        if !exclusive_control || !zero_trigger_delay {
            return Err(err(WorkflowErrorCode::PermissionRequired,"DC polling requires explicit exclusive and zero-delay authority; driver verifies fixed range/NPLC, math and autozero off"));
        }
        Ok(Self {
            count,
            delay: delay_after_completion,
            options,
        })
    }
    pub fn count(&self) -> usize {
        self.count
    }
}
#[derive(Clone)]
pub struct ScopeCapturePlan {
    pub(crate) channels: Vec<u32>,
    pub(crate) available: Vec<u32>,
    pub(crate) required_representation: Option<WaveformRepresentation>,
    pub(crate) host_representation: Option<WaveformRepresentation>,
    pub(crate) max_values: usize,
    pub(crate) options: WorkflowOptions,
}
impl ScopeCapturePlan {
    pub fn new(
        channels: impl IntoIterator<Item = u32>,
        host_declared_available_channels: impl IntoIterator<Item = u32>,
        options: WorkflowOptions,
        max_total_voltage_values: usize,
        required_representation: Option<WaveformRepresentation>,
        host_declared_representation: Option<WaveformRepresentation>,
    ) -> WorkflowResult<Self> {
        let channels: Vec<_> = channels.into_iter().take(MAX_CHANNELS + 1).collect();
        let available: Vec<_> = host_declared_available_channels
            .into_iter()
            .take(MAX_CHANNELS + 1)
            .collect();
        let valid = |v: &Vec<u32>| {
            !v.is_empty()
                && v.len() <= MAX_CHANNELS
                && v.iter().all(|v| *v > 0)
                && v.iter().collect::<BTreeSet<_>>().len() == v.len()
        };
        if !valid(&channels)
            || !valid(&available)
            || channels.iter().any(|c| !available.contains(c))
            || !(1..=MAX_OBSERVATIONS).contains(&max_total_voltage_values)
            || required_representation.is_some()
                && required_representation != host_declared_representation
        {
            return Err(err(WorkflowErrorCode::InvalidPlan,"capture requires unique available channels, bounded values and matching host representation authority"));
        }
        Ok(Self {
            channels,
            available,
            options,
            max_values: max_total_voltage_values,
            required_representation,
            host_representation: host_declared_representation,
        })
    }
    pub fn channels(&self) -> &[u32] {
        &self.channels
    }
    pub fn host_declared_available_channels(&self) -> &[u32] {
        &self.available
    }
    pub fn host_declared_representation(&self) -> Option<WaveformRepresentation> {
        self.host_representation
    }
}
/// A bounded, explicitly requested alternative to the blocking ScopeCapturePlan recipe.
/// The poll window begins after accepting Single. The outer timeout also covers stop/fetch.
#[derive(Clone)]
pub struct BoundedScopeCapturePlan {
    pub(crate) capture: ScopeCapturePlan,
    pub(crate) poll_window: Duration,
    pub(crate) poll_interval: Duration,
}
impl BoundedScopeCapturePlan {
    pub const REQUIRED_OPERATIONS: [CatalogOperation; 4] = [
        CatalogOperation::OscilloscopeSingle,
        CatalogOperation::OscilloscopePollSingle,
        CatalogOperation::OscilloscopeAbortAcquisition,
        CatalogOperation::OscilloscopeCaptureWaveform,
    ];

    pub fn new(
        capture: ScopeCapturePlan,
        poll_window: Duration,
        poll_interval: Duration,
    ) -> WorkflowResult<Self> {
        if poll_window.is_zero()
            || poll_window >= capture.options.timeout()
            || poll_interval < Duration::from_millis(1)
            || poll_interval > poll_window
            || poll_window.as_nanos().div_ceil(poll_interval.as_nanos()) > MAX_OBSERVATIONS as u128
        {
            return Err(err(
                WorkflowErrorCode::InvalidPlan,
                "require 1 ms <= interval <= poll window < workflow timeout and at most 1M polls",
            ));
        }
        Ok(Self {
            capture,
            poll_window,
            poll_interval,
        })
    }

    pub fn capture(&self) -> &ScopeCapturePlan {
        &self.capture
    }
    pub fn poll_window(&self) -> Duration {
        self.poll_window
    }
    pub fn poll_interval(&self) -> Duration {
        self.poll_interval
    }

    pub fn requirements(
        &self,
        mode: instrument_api::ExecutionMode,
    ) -> WorkflowResult<WorkflowRequirements> {
        WorkflowRequirements::new(
            mode,
            RequirementSet {
                operations: Self::REQUIRED_OPERATIONS.into(),
                channels: self.capture.channels.iter().copied().collect(),
                ..Default::default()
            },
        )
    }
}

/// A verified stop means the last accepted status was pending. It is not a DUT verdict.
#[derive(Debug, Clone)]
pub enum ScopeAcquisition {
    Captured(ScopeCaptureGroup),
    PendingAborted,
}

#[derive(Clone)]
pub struct ZeroSpanPlan {
    pub(crate) setup: Vec<CatalogRequest>,
    pub(crate) carrier_hz: f64,
    pub(crate) input_ohms: f64,
    pub(crate) unit: SpectrumAmplitudeUnit,
    pub(crate) reference_level: f64,
    pub(crate) sweep_seconds: f64,
    pub(crate) poll_interval: Duration,
    pub(crate) max_queries: usize,
    pub(crate) options: WorkflowOptions,
    pub(crate) tolerance: f64,
    pub(crate) calibration: Option<f64>,
}
/// Explicit zero-span settings. Backend-reported impedance is not an independent
/// physical readback. No recipe infers calibration or ungated sweep mode.
pub struct ZeroSpanSettings {
    pub carrier_hz: f64,
    pub input_ohms: f64,
    pub unit: SpectrumAmplitudeUnit,
    pub reference_level: f64,
    pub sweep_seconds: f64,
    pub poll_interval: Duration,
    pub max_readiness_queries: usize,
    pub sweep_time_tolerance_seconds: f64,
    pub ungated_normal_mode_confirmed: bool,
    pub declared_dbm_calibration_impedance_ohms: Option<f64>,
    pub require_actual_impedance_readback: bool,
}
impl ZeroSpanPlan {
    pub fn new(s: ZeroSpanSettings, options: WorkflowOptions) -> WorkflowResult<Self> {
        let valid = s.carrier_hz.is_finite()
            && s.carrier_hz > 0.0
            && s.carrier_hz.fract() == 0.0
            && s.input_ohms.is_finite()
            && s.input_ohms > 0.0
            && s.reference_level.is_finite()
            && s.sweep_seconds.is_finite()
            && s.sweep_seconds > 0.0
            && s.sweep_time_tolerance_seconds.is_finite()
            && s.sweep_time_tolerance_seconds >= 0.0
            && !s.poll_interval.is_zero()
            && s.poll_interval <= Duration::from_secs(86400)
            && (1..=MAX_OBSERVATIONS).contains(&s.max_readiness_queries)
            && match s.unit {
                SpectrumAmplitudeUnit::Dbm => {
                    matches!(s.input_ohms, 50.0 | 75.0)
                        && s.declared_dbm_calibration_impedance_ohms == Some(s.input_ohms)
                }
                SpectrumAmplitudeUnit::Dbv => s.declared_dbm_calibration_impedance_ohms.is_none(),
            };
        if !valid {
            return Err(err(
                WorkflowErrorCode::InvalidPlan,
                "invalid zero-span settings or unit/calibration authority; 1Mohm requires dBV",
            ));
        }
        if !s.ungated_normal_mode_confirmed {
            return Err(err(
                WorkflowErrorCode::PermissionRequired,
                "explicit ungated normal-mode declaration required",
            ));
        }
        if s.require_actual_impedance_readback {
            return Err(err(
                WorkflowErrorCode::UnsupportedLifecycle,
                "backend settings cannot establish physical impedance readback",
            ));
        }
        let setup = vec![
            CatalogRequest::SpectrumAnalyzerSetReferenceLevel {
                level: s.reference_level,
                amplitude_unit: s.unit,
            },
            CatalogRequest::SpectrumAnalyzerSetInputImpedance { ohms: s.input_ohms },
            CatalogRequest::SpectrumAnalyzerSetCenterFrequency { hz: s.carrier_hz },
            CatalogRequest::SpectrumAnalyzerSetSpan { hz: 0.0 },
            CatalogRequest::SpectrumAnalyzerSetSweepTime {
                seconds: s.sweep_seconds,
            },
            CatalogRequest::SpectrumAnalyzerSingleSweep,
        ];
        for request in &setup {
            request.validate()?;
        }
        Ok(Self {
            setup,
            carrier_hz: s.carrier_hz,
            input_ohms: s.input_ohms,
            unit: s.unit,
            reference_level: s.reference_level,
            sweep_seconds: s.sweep_seconds,
            poll_interval: s.poll_interval,
            max_queries: s.max_readiness_queries,
            options,
            tolerance: s.sweep_time_tolerance_seconds,
            calibration: s.declared_dbm_calibration_impedance_ohms,
        })
    }
    pub fn reference_level(&self) -> f64 {
        self.reference_level
    }
    pub fn poll_interval(&self) -> Duration {
        self.poll_interval
    }
    pub fn max_readiness_queries(&self) -> usize {
        self.max_queries
    }
    pub fn sweep_time_tolerance_seconds(&self) -> f64 {
        self.tolerance
    }
    pub fn carrier_hz(&self) -> f64 {
        self.carrier_hz
    }
    pub fn input_ohms(&self) -> f64 {
        self.input_ohms
    }
    pub fn unit(&self) -> SpectrumAmplitudeUnit {
        self.unit
    }
    pub fn sweep_seconds(&self) -> f64 {
        self.sweep_seconds
    }
    pub fn declared_dbm_calibration_impedance_ohms(&self) -> Option<f64> {
        self.calibration
    }
}
